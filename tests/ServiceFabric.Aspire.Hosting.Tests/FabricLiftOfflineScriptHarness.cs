using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ServiceFabric.Aspire.Hosting.Tests;

public sealed class FabricLiftOfflineScriptHarness : IDisposable
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private const string ScriptResourcePrefix = "FabricLift.Scripts.";

    public FabricLiftOfflineScriptHarness()
    {
        RootDirectory = Path.Combine(Path.GetTempPath(), $"fl-sdet-{Guid.NewGuid():N}");
        ScriptDirectory = Path.Combine(RootDirectory, "scripts");
        Directory.CreateDirectory(ScriptDirectory);
        PowerShellPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe"
        );

        var assembly = typeof(ServiceFabricClusterResource).Assembly;
        foreach (var resourceName in assembly.GetManifestResourceNames())
        {
            if (!resourceName.StartsWith(ScriptResourcePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var fileName = resourceName[ScriptResourcePrefix.Length..];
            using var source =
                assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException($"Missing resource stream: {resourceName}");
            using var destination = File.Open(
                Path.Combine(ScriptDirectory, fileName),
                FileMode.CreateNew,
                FileAccess.Write
            );
            source.CopyTo(destination);
        }
    }

    public string RootDirectory { get; }
    public string ScriptDirectory { get; }
    public string PowerShellPath { get; }
    public string EntryPointPath => Path.Combine(ScriptDirectory, "FabricLift.ps1");

    public (string Work, string Data, string Log) CreateIsolatedRoots(string prefix)
    {
        var baseDir = Path.Combine(RootDirectory, prefix);
        return (
            Path.Combine(baseDir, "work"),
            Path.Combine(baseDir, "cluster-data"),
            Path.Combine(baseDir, "cluster-log")
        );
    }

    public string CreateDirectoryPackage(string folderName, string manifestXml)
    {
        var packageDir = Path.Combine(RootDirectory, folderName);
        Directory.CreateDirectory(packageDir);
        File.WriteAllText(
            Path.Combine(packageDir, "ApplicationManifest.xml"),
            manifestXml,
            Utf8NoBom
        );
        return packageDir;
    }

    public string CreateSfpkgArchive(
        string archiveFileName,
        IReadOnlyDictionary<string, string> entries
    )
    {
        var archivePath = Path.Combine(RootDirectory, archiveFileName);
        using var stream = File.Open(archivePath, FileMode.CreateNew, FileAccess.Write);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (entryPath, content) in entries)
        {
            var entry = archive.CreateEntry(entryPath);
            using var writer = new StreamWriter(entry.Open(), Utf8NoBom);
            writer.Write(content);
        }

        return archivePath;
    }

    public string CreateDirectoryJunction(string linkName, string targetDirectory)
    {
        Directory.CreateDirectory(targetDirectory);
        var linkPath = Path.Combine(RootDirectory, linkName);
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("/c");
        start.ArgumentList.Add("mklink");
        start.ArgumentList.Add("/J");
        start.ArgumentList.Add(linkPath);
        start.ArgumentList.Add(targetDirectory);
        using var process =
            Process.Start(start) ?? throw new InvalidOperationException("cmd.exe failed to start.");
        process.WaitForExit(15000);
        Assert.AreEqual(0, process.ExitCode, "Failed to create test directory junction.");
        return linkPath;
    }

    public static string GetRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "FabricLift.slnx")))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new InvalidOperationException(
            "Could not locate FabricLift.slnx above test base directory."
        );
    }

    public FabricLiftScriptResult RunEntryPoint(string stdinJson, params string[] extraArguments) =>
        RunEntryPoint(stdinJson, mockDedicatedHost: false, extraArguments);

    public FabricLiftScriptResult RunEntryPoint(
        string stdinJson,
        bool mockDedicatedHost,
        params string[] extraArguments
    )
    {
        var start = new ProcessStartInfo(PowerShellPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = ScriptDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
        };
        start.ArgumentList.Add("-NoLogo");
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-ExecutionPolicy");
        start.ArgumentList.Add("Bypass");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(EntryPointPath);
        foreach (var extra in extraArguments)
        {
            start.ArgumentList.Add(extra);
        }

        return ExecuteProcess(start, stdinJson, mockDedicatedHost);
    }

    public FabricLiftScriptResult RunIsolatedScript(
        string scriptBody,
        bool mockDedicatedHost = false
    )
    {
        var runnerPath = Path.Combine(RootDirectory, $"runner-{Guid.NewGuid():N}.ps1");
        File.WriteAllText(
            runnerPath,
            mockDedicatedHost ? BlockHostCommands + "\n" + scriptBody : scriptBody,
            Utf8NoBom
        );
        var start = new ProcessStartInfo(PowerShellPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = ScriptDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
        };
        start.ArgumentList.Add("-NoLogo");
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-ExecutionPolicy");
        start.ArgumentList.Add("Bypass");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(runnerPath);
        return ExecuteProcess(start, stdinText: string.Empty, mockDedicatedHost);
    }

    private const string BlockHostCommands = """
        function Get-ItemProperty { throw 'Registry reads must be mocked.' }
        function Get-Service { throw 'Service reads must be mocked.' }
        function Get-Process { throw 'Process reads must be mocked.' }
        function Get-CimInstance { throw 'CIM reads must be mocked.' }
        function Get-NetTCPConnection { throw 'TCP reads must be mocked.' }
        function Get-NetUDPEndpoint { throw 'UDP reads must be mocked.' }
        function Connect-ServiceFabricCluster { throw 'Cluster connection must be mocked.' }
        function Get-ServiceFabricApplication { throw 'Application inventory must be mocked.' }
        function Get-ServiceFabricApplicationType { throw 'Application type inventory must be mocked.' }
        function Get-ServiceFabricNodeConfiguration { throw 'Node configuration reads must be mocked.' }
        function New-ServiceFabricNodeConfiguration { throw 'Native configuration must be mocked.' }
        function Remove-ServiceFabricNodeConfiguration { throw 'Native removal must be mocked.' }
        function Start-Service { throw 'Service start must be mocked.' }
        function Stop-Service { throw 'Service stop must be mocked.' }
        function Restart-Service { throw 'Service restart must be mocked.' }
        function Set-Service { throw 'Service configuration must be mocked.' }
        function Set-ItemProperty { throw 'Registry write must be mocked.' }
        function Remove-ItemProperty { throw 'Registry removal must be mocked.' }
        """;

    private FabricLiftScriptResult ExecuteProcess(
        ProcessStartInfo start,
        string stdinText,
        bool mockDedicatedHost = false
    )
    {
        start.Environment["TEMP"] = RootDirectory;
        start.Environment["TMP"] = RootDirectory;
        start.Environment["LOCALAPPDATA"] = RootDirectory;
        if (mockDedicatedHost)
        {
            // Dedicated fixtures stub Service Fabric and registry calls. Only this child
            // simulates a host without native root environment overrides.
            start.Environment.Remove("FabricDataRoot");
            start.Environment.Remove("FabricLogRoot");
        }
        else
        {
            start.Environment["FabricDataRoot"] = Path.Combine(RootDirectory, "native-data");
            start.Environment["FabricLogRoot"] = Path.Combine(RootDirectory, "native-log");
        }
        using var process =
            Process.Start(start)
            ?? throw new InvalidOperationException("Windows PowerShell 5.1 did not start.");
        process.StandardInput.Write(stdinText);
        process.StandardInput.Close();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(180000))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            throw new TimeoutException("Offline PowerShell harness timed out.");
        }

        Task.WaitAll(stdoutTask, stderrTask);
        return new FabricLiftScriptResult(process.ExitCode, stdoutTask.Result, stderrTask.Result);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(RootDirectory))
            {
                Directory.Delete(RootDirectory, recursive: true);
            }
        }
        catch (IOException)
        {
            // Preserve non-throwing cleanup if an external handle lingers briefly.
        }
        catch (UnauthorizedAccessException)
        {
            // Preserve non-throwing cleanup if an external handle lingers briefly.
        }
    }
}
