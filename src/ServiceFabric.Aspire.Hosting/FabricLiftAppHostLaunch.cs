using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ServiceFabric.Aspire.Hosting;

internal static class FabricLiftAppHostLaunch
{
    internal const string HandoffArgument = "--fabriclift-elevated-handoff=true";
    private const string StandaloneArgument = "--fabriclift-standalone=true";
    private const int DllPathSlotSize = 1024;
    private const int WindowsHandleEof = 38;
    private static readonly byte[] SdkBundleMarker = Convert.FromHexString(
        "8B1202B96A612038727B930214D7A03213F5B9E6EFAE3318EE3B2DCE24B36AAE"
    );

    // ShellExecute does not promise to replay the caller's configuration or tooling environment.
    private static readonly HashSet<string> OrdinaryEnvironment = new(
        StringComparer.OrdinalIgnoreCase
    )
    {
        "ALLUSERSPROFILE",
        "APPDATA",
        "CLIENTNAME",
        "COMMONPROGRAMFILES",
        "COMMONPROGRAMFILES(X86)",
        "COMMONPROGRAMW6432",
        "COMPUTERNAME",
        "COMSPEC",
        "DRIVERDATA",
        "HOMEDRIVE",
        "HOMEPATH",
        "LOCALAPPDATA",
        "LOGONSERVER",
        "NUMBER_OF_PROCESSORS",
        "ONEDRIVE",
        "OS",
        "PATH",
        "PATHEXT",
        "POWERSHELL_DISTRIBUTION_CHANNEL",
        "PROCESSOR_ARCHITECTURE",
        "PROCESSOR_ARCHITEW6432",
        "PROCESSOR_IDENTIFIER",
        "PROCESSOR_LEVEL",
        "PROCESSOR_REVISION",
        "PROGRAMDATA",
        "PROGRAMFILES",
        "PROGRAMFILES(X86)",
        "PROGRAMW6432",
        "PROMPT",
        "PSMODULEPATH",
        "PUBLIC",
        "SESSIONNAME",
        "SYSTEMDRIVE",
        "SYSTEMROOT",
        "TEMP",
        "TMP",
        "USERDNSDOMAIN",
        "USERDOMAIN",
        "USERDOMAIN_ROAMINGPROFILE",
        "USERNAME",
        "USERPROFILE",
        "WINDIR",
        "WT_PROFILE_ID",
        "WT_SESSION",
    };

    internal static string Validate(Assembly? appHostAssembly)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw Refuse("PromptForAppHost requires Windows.");
        }

        try
        {
            using var current = Process.GetCurrentProcess();
            CheckSession(current);

            var entry = Assembly.GetEntryAssembly();
            if (entry?.EntryPoint is null || entry != appHostAssembly)
            {
                throw Refuse(
                    "The managed entry assembly is not the configured Aspire AppHost assembly."
                );
            }

            var executable = Environment.ProcessPath;
            var dll = entry.Location;
            if (
                !MatchesBuildLayout(
                    executable,
                    dll,
                    entry.GetName().Name,
                    Environment.CurrentDirectory
                )
            )
            {
                throw Refuse(
                    "Run the built AppHost EXE next to its managed DLL from the output directory on a fixed local drive."
                );
            }

            if (!HasProjectEvidence(entry))
            {
                throw Refuse(
                    "The managed AppHost lacks unambiguous Aspire project build metadata."
                );
            }

            var stem = Path.ChangeExtension(dll, null);
            CheckLocalFile(executable);
            CheckLocalFile(dll);
            CheckLocalFile(stem + ".deps.json");
            CheckLocalFile(stem + ".runtimeconfig.json");
            if (!IsSdkAppHost(executable, Path.GetFileName(dll)))
            {
                throw Refuse(
                    "The executable is not a supported unbundled .NET SDK AppHost with local build output."
                );
            }

            return executable;
        }
        catch (Exception error)
            when (error
                    is IOException
                        or UnauthorizedAccessException
                        or BadImageFormatException
                        or ArgumentException
                        or Win32Exception
            )
        {
            // Native and I/O exceptions can expose local paths and configuration.
            throw Refuse("Could not verify the local AppHost build and launch context.");
        }
    }

    [SupportedOSPlatform("windows")]
    private static void CheckSession(Process current)
    {
        var arguments = Environment.GetCommandLineArgs().AsSpan(1);
        if (arguments is [HandoffArgument])
        {
            throw Refuse("The replacement AppHost did not obtain effective administrator rights.");
        }

        if (Debugger.IsAttached)
        {
            throw Refuse(
                "An attached debugger is not supported; start the EXE outside the debugger."
            );
        }

        if (
            !Environment.UserInteractive
            || current.SessionId == 0
            || Console.IsInputRedirected
            || Console.IsOutputRedirected
            || Console.IsErrorRedirected
        )
        {
            throw Refuse("An interactive console with no standard stream redirection is required.");
        }

        if (arguments is not [StandaloneArgument])
        {
            throw Refuse(
                $"Pass only {StandaloneArgument}; command-line configuration is not replayed."
            );
        }

        if (
            Environment
                .GetEnvironmentVariables()
                .Keys.Cast<string>()
                .Any(name => !OrdinaryEnvironment.Contains(name))
        )
        {
            throw Refuse(
                "Extra environment variables are not supported. Use a clean terminal and local configuration."
            );
        }

        if (!HasStandaloneParent(current))
        {
            throw Refuse(
                "Start the EXE directly from cmd.exe, Windows PowerShell, or installed PowerShell 7."
            );
        }
    }

    internal static InvalidOperationException Refuse(string reason) =>
        new(
            $"FabricLift did not request elevation. {reason} No cluster changes occurred. "
                + "For other launch scenarios select RequireElevatedAppHost and start as Administrator."
        );

    [SupportedOSPlatform("windows")]
    private static bool HasProjectEvidence(Assembly entry)
    {
        var metadata = entry.GetCustomAttributes<AssemblyMetadataAttribute>().ToArray();
        var directories = metadata
            .Where(attribute => attribute.Key == "apphostprojectpath")
            .ToArray();
        var projects = metadata.Where(attribute => attribute.Key == "apphostprojectname").ToArray();
        if (
            directories is not [{ Value: string directory }]
            || projects is not [{ Value: string project }]
            || !string.Equals(
                Path.GetExtension(project),
                ".csproj",
                StringComparison.OrdinalIgnoreCase
            )
            || !string.Equals(Path.GetFileName(project), project, StringComparison.Ordinal)
            || !IsFixedLocalPath(directory)
        )
        {
            return false;
        }

        CheckLocalFile(Path.Combine(directory, project));
        return true;
    }

    private static bool MatchesBuildLayout(
        [NotNullWhen(true)] string? executable,
        string dll,
        string? assemblyName,
        string directory
    ) =>
        IsFixedLocalPath(executable)
        && IsFixedLocalPath(dll)
        && string.Equals(Path.GetExtension(dll), ".dll", StringComparison.OrdinalIgnoreCase)
        && string.Equals(
            Path.GetFileNameWithoutExtension(dll),
            assemblyName,
            StringComparison.Ordinal
        )
        // Case-only directory differences can select a different configuration on case-sensitive NTFS.
        && string.Equals(Path.ChangeExtension(dll, ".exe"), executable, StringComparison.Ordinal)
        && string.Equals(Path.GetDirectoryName(executable), directory, StringComparison.Ordinal);

    private static bool IsFixedLocalPath([NotNullWhen(true)] string? path) =>
        path is { Length: >= 3 }
        && char.IsAsciiLetter(path[0])
        && path[1] == ':'
        && path[2] == '\\'
        && !path.AsSpan(2).Contains(':')
        && string.Equals(Path.GetFullPath(path), path, StringComparison.OrdinalIgnoreCase)
        && new DriveInfo(path[..3]).DriveType == DriveType.Fixed;

    [SupportedOSPlatform("windows")]
    private static void CheckLocalFile(string path)
    {
        if (!IsFixedLocalPath(path))
        {
            throw Refuse(
                "AppHost build files must use ordinary paths on a fixed local drive, not alternate streams."
            );
        }

        for (string? entry = path; entry is not null; entry = Path.GetDirectoryName(entry))
        {
            var attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw Refuse("An AppHost build path contains a reparse point.");
            }

            if (entry == path && (attributes & FileAttributes.Directory) != 0)
            {
                throw Refuse("An expected AppHost build file is a directory.");
            }

            RefuseZoneIdentifier(entry);
        }
    }

    private static void RefuseZoneIdentifier(string path)
    {
        // Enumerate streams on files and directories. File.Exists cannot distinguish absent from inaccessible metadata.
        var handle = FindFirstStreamW(path, 0, out var stream, 0); // FindStreamInfoStandard
        if (handle == -1)
        {
            CheckEndOfStreams();
            return;
        }

        try
        {
            do
            {
                if (
                    string.Equals(
                        stream.Name,
                        ":Zone.Identifier:$DATA",
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                {
                    throw Refuse(
                        "An AppHost build file or its ancestor has a Zone.Identifier stream."
                    );
                }
            } while (FindNextStreamW(handle, out stream));

            CheckEndOfStreams();
        }
        finally
        {
            _ = FindClose(handle);
        }
    }

    private static void CheckEndOfStreams()
    {
        if (Marshal.GetLastPInvokeError() != WindowsHandleEof)
        {
            throw Refuse("Could not inspect AppHost build paths for a Zone.Identifier stream.");
        }
    }

    private static bool IsSdkAppHost(string executable, string dllName)
    {
        using var file = File.OpenRead(executable);
        if (file.Length > 4 * 1024 * 1024)
        {
            return false;
        }

        using var pe = new PEReader(file, PEStreamOptions.PrefetchEntireImage);
        if (
            !pe.PEHeaders.IsExe
            || pe.PEHeaders.CorHeader is not null
            || pe.PEHeaders.PEHeader?.Subsystem != Subsystem.WindowsCui
        )
        {
            return false;
        }

        var image = pe.GetSectionData(".data").GetContent().AsSpan();
        // Native SDK apphosts tag the bundle offset with a marker. A zero offset means unbundled.
        var marker = image.IndexOf(SdkBundleMarker);
        if (
            marker < sizeof(long)
            || marker != image.LastIndexOf(SdkBundleMarker)
            || image.Slice(marker - sizeof(long), sizeof(long)).ContainsAnyExcept((byte)0)
        )
        {
            return false;
        }

        // The SDK puts the managed path in a fixed UTF-8 slot. A suffix (e.g. sub\App.dll) is not the sibling path.
        var dll = Encoding.UTF8.GetBytes(dllName);
        if (dll.Length == 0 || dll.Length >= DllPathSlotSize)
        {
            return false;
        }

        var offset = image.IndexOf(dll);
        return offset > 0
            && image[offset - 1] == 0
            && offset == image.LastIndexOf(dll)
            && image.Length - offset >= DllPathSlotSize
            && !image
                .Slice(offset + dll.Length, DllPathSlotSize - dll.Length)
                .ContainsAnyExcept((byte)0);
    }

    private static bool HasStandaloneParent(Process current)
    {
        using var snapshot = CreateToolhelp32Snapshot(2, 0); // TH32CS_SNAPPROCESS
        var process = new ProcessEntry
        {
            Size = (uint)Marshal.SizeOf<ProcessEntry>(),
            Executable = "",
        };
        if (snapshot.IsInvalid || !Process32FirstW(snapshot, ref process))
        {
            return false;
        }

        do
        {
            if (process.ProcessId != current.Id || process.ParentProcessId is 0 or > int.MaxValue)
            {
                continue;
            }

            try
            {
                using var parent = Process.GetProcessById((int)process.ParentProcessId);
                var path = parent.MainModule?.FileName;
                var system = Environment.SystemDirectory;
                var programFiles = Environment.GetFolderPath(
                    Environment.SpecialFolder.ProgramFiles
                );
                return parent.StartTime <= current.StartTime
                    && (
                        string.Equals(
                            path,
                            Path.Combine(system, "cmd.exe"),
                            StringComparison.OrdinalIgnoreCase
                        )
                        || string.Equals(
                            path,
                            Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe"),
                            StringComparison.OrdinalIgnoreCase
                        )
                        || (
                            IsFixedLocalPath(programFiles)
                            && string.Equals(
                                path,
                                Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe"),
                                StringComparison.OrdinalIgnoreCase
                            )
                        )
                    );
            }
            catch (Exception error) when (error is InvalidOperationException or ArgumentException)
            {
                return false; // A parent that disappeared cannot be verified.
            }
        } while (Process32NextW(snapshot, ref process));

        return false;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public nuint DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int BasePriority;
        public uint Flags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string Executable;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileStreamEntry
    {
        public long Size;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)] // WIN32_FIND_STREAM_DATA: MAX_PATH + 36
        public string Name;
    }

    [DllImport(
        "kernel32.dll",
        CharSet = CharSet.Unicode,
        ExactSpelling = true,
        SetLastError = true
    )]
    private static extern nint FindFirstStreamW(
        string path,
        int infoLevel,
        out FileStreamEntry data,
        uint flags
    );

    [DllImport(
        "kernel32.dll",
        CharSet = CharSet.Unicode,
        ExactSpelling = true,
        SetLastError = true
    )]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextStreamW(nint handle, out FileStreamEntry data);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(nint handle);
}
