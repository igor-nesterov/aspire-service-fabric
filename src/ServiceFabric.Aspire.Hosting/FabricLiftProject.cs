using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace ServiceFabric.Aspire.Hosting;

internal static class FabricLiftProject
{
    private static readonly TimeSpan Deadline = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan HostDiscoveryDeadline = TimeSpan.FromSeconds(30);
    private const string LegacyServiceFabricProps =
        "Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.props";
    private const string LegacyServiceFabricTargets =
        "Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.targets";

    internal static void CheckConfiguration(string configuration)
    {
        if (
            configuration is not { Length: > 0 and <= 64 }
            || !configuration.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
        )
        {
            throw new ArgumentException(
                "Use a configuration of 1-64 ASCII letters, digits, dashes or underscores.",
                nameof(configuration)
            );
        }
    }

    internal static string Normalize(string projectPath, string appHostDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        if (
            HasUnsafeCharacters(projectPath)
            || (Path.IsPathRooted(projectPath) && !Path.IsPathFullyQualified(projectPath))
            || HasUnsafeRawSegments(projectPath)
        )
        {
            throw new ArgumentException("Use a safe, local .sfproj path.", nameof(projectPath));
        }

        var full = Path.GetFullPath(projectPath, appHostDirectory);
        if (
            !Path.GetExtension(full).Equals(".sfproj", StringComparison.OrdinalIgnoreCase)
            || !IsSafeFullPath(full)
        )
        {
            throw new ArgumentException("Use a safe, local .sfproj path.", nameof(projectPath));
        }

        return full;
    }

    private static bool HasUnsafeRawSegments(string path) =>
        path[(Path.GetPathRoot(path)?.Length ?? 0)..]
            .Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries
            )
            .Any(segment =>
                segment is not ("." or "..") && (segment.Contains(':') || segment[^1] is '.' or ' ')
            );

    // PackageLocation is interpolated in upstream MSBuild property expressions and in a
    // quoted cmd.exe rmdir command. ArgumentList alone cannot make that safe.
    internal static bool IsSafeFullPath(string path)
    {
        var windows = OperatingSystem.IsWindows();
        if (
            !Path.IsPathFullyQualified(path)
            || HasUnsafeCharacters(path)
            || (
                windows
                && (
                    path.Length < 4
                    || !char.IsAsciiLetter(path[0])
                    || path[1] != ':'
                    || path[2] != '\\'
                )
            )
        )
        {
            return false;
        }

        return path[(windows ? 3 : 1)..]
            .Split(Path.DirectorySeparatorChar)
            .All(segment =>
                segment.Length > 0 && !segment.Contains(':') && segment[^1] is not ('.' or ' ')
            );
    }

    private static bool HasUnsafeCharacters(string path) =>
        path.Any(c =>
            !char.IsAsciiLetterOrDigit(c)
            && c is not ('-' or '_' or '.' or ' ' or '\\' or '/' or ':')
        );

    [SupportedOSPlatform("windows")]
    internal static async Task PackageAsync(
        string projectPath,
        string configuration,
        string output,
        CancellationToken token
    )
    {
        token.ThrowIfCancellationRequested();
        FabricLiftProcess.AssertNoReparsePath(projectPath);
        if (!File.Exists(projectPath))
        {
            throw new FabricLiftPreparationFailure("Service Fabric project file is missing.");
        }

        var (executable, desktop) = await FindBuildHostAsync(projectPath, token)
            .ConfigureAwait(false);
        FabricLiftProcess.AssertNoReparsePath(executable);
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(projectPath),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (!desktop)
        {
            start.ArgumentList.Add("msbuild");
        }
        else
        {
            start.ArgumentList.Add("-p:RestorePackagesConfig=true");
        }

        foreach (
            var argument in new[]
            {
                projectPath,
                "-restore",
                "-t:Package",
                "-noAutoResponse",
                "-maxCpuCount:1",
                "-nodeReuse:false",
                "-p:UseSharedCompilation=false",
                "-p:Platform=x64",
                "-p:AddCorrelationIds=false",
                $"-p:Configuration={configuration}",
                $"-p:PackageLocation={output}",
            }
        )
        {
            start.ArgumentList.Add(argument);
        }

        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(Deadline);
        var bounded = deadline.Token;
        bounded.ThrowIfCancellationRequested();
        using var process =
            Process.Start(start) ?? throw new Win32Exception("MSBuild did not start.");
        try
        {
            await Task.WhenAll(
                    process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, bounded),
                    process.StandardError.BaseStream.CopyToAsync(Stream.Null, bounded),
                    process.WaitForExitAsync(bounded)
                )
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new FabricLiftPreparationFailure(
                "Service Fabric Package exceeded its 10-minute deadline."
            );
        }
        finally
        {
            try
            {
                await FabricLiftProcess.StopProcessTreeAsync(process).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                throw new FabricLiftPreparationFailure(
                    "MSBuild did not exit after tree termination."
                );
            }
        }

        if (process.ExitCode != 0)
        {
            var host = desktop ? "Visual Studio MSBuild" : "dotnet msbuild";
            throw new FabricLiftPreparationFailure(
                $"Service Fabric Package failed in {host} (exit {process.ExitCode}). "
                    + "Run restore and the Package target with that host to inspect build errors."
            );
        }
    }

    private static async Task<(string Executable, bool Desktop)> FindBuildHostAsync(
        string projectPath,
        CancellationToken token
    )
    {
        if (RequiresDesktopBuildHost(projectPath, out var toolImports))
        {
            var discovery = await DiscoverVisualStudioInstallationsAsync(token)
                .ConfigureAwait(false);
            return (SelectVisualStudioBuildHost(discovery, projectPath, toolImports), true);
        }

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (Path.IsPathFullyQualified(programFiles))
        {
            var executable = Path.Combine(programFiles, "dotnet", "dotnet.exe");
            if (File.Exists(executable))
            {
                return (executable, false);
            }
        }

        throw new FabricLiftPreparationFailure(
            "Service Fabric Package requires dotnet SDK in Program Files."
        );
    }

    private static bool RequiresDesktopBuildHost(string projectPath, out string[] toolImports)
    {
        var project = XDocument.Load(projectPath);
        toolImports = project
            .Descendants()
            .Where(element =>
                element.Name.LocalName.Equals("Import", StringComparison.OrdinalIgnoreCase)
            )
            .SelectMany(element =>
                element
                    .Attributes()
                    .Where(attribute =>
                        attribute.Name.LocalName.Equals(
                            "Project",
                            StringComparison.OrdinalIgnoreCase
                        )
                    )
            )
            .Select(attribute => attribute.Value.Trim())
            .Where(import =>
                import.Contains("Service Fabric Tools", StringComparison.OrdinalIgnoreCase)
                || import.Contains(LegacyServiceFabricProps, StringComparison.OrdinalIgnoreCase)
                || import.Contains(LegacyServiceFabricTargets, StringComparison.OrdinalIgnoreCase)
            )
            .ToArray();
        return toolImports.Length != 0
            || File.Exists(Path.Combine(Path.GetDirectoryName(projectPath)!, "packages.config"));
    }

    private static async Task<string> DiscoverVisualStudioInstallationsAsync(
        CancellationToken token
    )
    {
        token.ThrowIfCancellationRequested();
        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!Path.IsPathFullyQualified(programFilesX86))
        {
            throw new FabricLiftPreparationFailure(
                "Legacy Service Fabric project requires the Visual Studio Installer."
            );
        }

        var vswhere = Path.Combine(
            programFilesX86,
            "Microsoft Visual Studio",
            "Installer",
            "vswhere.exe"
        );
        if (!File.Exists(vswhere))
        {
            throw new FabricLiftPreparationFailure(
                "Legacy Service Fabric project requires Visual Studio Installer vswhere."
            );
        }

        try
        {
            FabricLiftProcess.AssertNoReparsePath(vswhere);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new FabricLiftPreparationFailure(
                "Visual Studio Installer discovery path is not trusted."
            );
        }

        var start = new ProcessStartInfo(vswhere)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (
            var argument in new[]
            {
                "-sort",
                "-products",
                "*",
                "-requires",
                "Microsoft.Component.MSBuild",
                "-format",
                "json",
                "-utf8",
            }
        )
        {
            start.ArgumentList.Add(argument);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(HostDiscoveryDeadline);
        var bounded = deadline.Token;
        Process process;
        try
        {
            process =
                Process.Start(start)
                ?? throw new FabricLiftPreparationFailure(
                    "Visual Studio build host discovery did not start."
                );
        }
        catch (Win32Exception)
        {
            throw new FabricLiftPreparationFailure(
                "Visual Studio build host discovery did not start."
            );
        }

        using (process)
        {
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync(bounded);
                var stderr = process.StandardError.ReadToEndAsync(bounded);
                await Task.WhenAll(stdout, stderr, process.WaitForExitAsync(bounded))
                    .ConfigureAwait(false);
                if (process.ExitCode != 0)
                {
                    throw new FabricLiftPreparationFailure(
                        "Visual Studio build host discovery failed."
                    );
                }

                return await stdout.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new FabricLiftPreparationFailure(
                    "Visual Studio build host discovery exceeded its 30-second deadline."
                );
            }
            finally
            {
                try
                {
                    await FabricLiftProcess.StopProcessTreeAsync(process).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    throw new FabricLiftPreparationFailure(
                        "Visual Studio build host discovery did not exit after tree termination."
                    );
                }
            }
        }
    }

    private static string SelectVisualStudioBuildHost(
        string discovery,
        string projectPath,
        string[] toolImports
    )
    {
        try
        {
            var projectDirectory = Path.GetDirectoryName(projectPath)!;
            using var installations = JsonDocument.Parse(discovery);
            foreach (var instance in installations.RootElement.EnumerateArray())
            {
                var installation = instance.GetProperty("installationPath").GetString();
                if (
                    installation is null
                    || !Path.IsPathFullyQualified(installation)
                    || Path.GetPathRoot(installation)?.Length != 3
                )
                {
                    throw new FabricLiftPreparationFailure(
                        "Visual Studio installation path is not a local drive path."
                    );
                }

                var msbuildRoot = Path.Combine(installation, "MSBuild");
                var executable = Path.Combine(
                    msbuildRoot,
                    "Current",
                    "Bin",
                    "amd64",
                    "MSBuild.exe"
                );
                if (!File.Exists(executable))
                {
                    continue;
                }

                if (!HasLegacyToolImports(toolImports, projectDirectory, msbuildRoot, instance))
                {
                    continue;
                }

                FabricLiftProcess.AssertNoReparsePath(executable);
                return executable;
            }
        }
        catch (Exception exception)
            when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new FabricLiftPreparationFailure(
                "Visual Studio Installer vswhere returned invalid installation metadata."
            );
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new FabricLiftPreparationFailure(
                "Visual Studio Service Fabric build host path is not trusted."
            );
        }

        throw new FabricLiftPreparationFailure(
            toolImports.Length != 0
                ? "No Visual Studio installation has x64 MSBuild and all direct Service Fabric Tools imports. Install the matching tools, check import paths, or deploy a prebuilt package."
                : "No Visual Studio installation has x64 MSBuild. Install Visual Studio or Build Tools with the MSBuild workload."
        );
    }

    private static bool HasLegacyToolImports(
        string[] imports,
        string projectDirectory,
        string msbuildRoot,
        JsonElement instance
    )
    {
        foreach (var import in imports)
        {
            var path = ResolveLegacyToolImport(import, projectDirectory, msbuildRoot, instance);
            if (!File.Exists(path))
            {
                return false;
            }

            FabricLiftProcess.AssertNoReparsePath(path);
        }

        return true;
    }

    private static string ResolveLegacyToolImport(
        string import,
        string projectDirectory,
        string msbuildRoot,
        JsonElement instance
    )
    {
        const string versionProperty = "$(VisualStudioVersion)";
        const string unsupported =
            "Cannot resolve a direct Service Fabric Tools import during host discovery. Use a direct local path or build externally and deploy a prebuilt package.";
        // Resolve only standard host/project paths. MSBuild owns evaluation of other expressions.
        var path = import.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        foreach (
            var (property, directory) in new[]
            {
                ("$(MSBuildExtensionsPath)", msbuildRoot),
                ("$(MSBuildExtensionsPath32)", msbuildRoot),
                ("$(MSBuildExtensionsPath64)", msbuildRoot),
                ("$(MSBuildProjectDirectory)", projectDirectory),
                ("$(MSBuildThisFileDirectory)", projectDirectory + Path.DirectorySeparatorChar),
            }
        )
        {
            if (path.StartsWith(property, StringComparison.OrdinalIgnoreCase))
            {
                path = directory + path[property.Length..];
                break;
            }
        }

        if (path.Contains(versionProperty, StringComparison.OrdinalIgnoreCase))
        {
            if (
                !Version.TryParse(
                    instance.GetProperty("installationVersion").GetString(),
                    out var version
                )
            )
            {
                throw new FabricLiftPreparationFailure(
                    "vswhere reported an invalid Visual Studio version."
                );
            }

            path = path.Replace(
                versionProperty,
                FormattableString.Invariant($"{version.Major}.0"),
                StringComparison.OrdinalIgnoreCase
            );
        }

        if (
            path.Contains("$(", StringComparison.Ordinal)
            || path.Contains("@(", StringComparison.Ordinal)
            || path.IndexOfAny(['%', '*', '?', ';']) >= 0
            || (Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path))
        )
        {
            throw new FabricLiftPreparationFailure(unsupported);
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path, projectDirectory);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            throw new FabricLiftPreparationFailure(unsupported);
        }

        if (Path.GetPathRoot(fullPath)?.Length != 3)
        {
            throw new FabricLiftPreparationFailure(unsupported);
        }

        return fullPath;
    }
}
