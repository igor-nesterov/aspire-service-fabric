using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;

namespace ServiceFabric.Aspire.Hosting;

[SupportedOSPlatform("windows")]
internal sealed class FabricLiftProcess : IDisposable
{
    private const string ScriptPrefix = "FabricLift.Scripts.";
    private const string EntryPoint = "FabricLift.ps1";
    private static readonly UTF8Encoding Utf8 = new(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true
    );
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _scriptDirectory;
    private readonly string _powerShell;
    private readonly ILogger _logger;

    internal FabricLiftProcess(ILogger logger)
    {
        _logger = logger;
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(system) || !Path.IsPathFullyQualified(profile))
        {
            throw new InvalidOperationException(
                "Windows system and local profile directories are required."
            );
        }

        _powerShell = Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe");
        _scriptDirectory = Path.Combine(profile, $"FabricLift-{Guid.NewGuid():N}");
        using var identity = WindowsIdentity.GetCurrent();
        var owner =
            identity.User
            ?? throw new InvalidOperationException("Current Windows user SID is unavailable.");
        var access = new DirectorySecurity();
        access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        access.AddAccessRule(
            new FileSystemAccessRule(
                owner,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow
            )
        );
        new DirectoryInfo(_scriptDirectory).Create(access);

        try
        {
            ExtractScripts();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal async Task<FabricLiftProtocol.Response> InvokeAsync(
        FabricLiftProtocol.Request request,
        CancellationToken cancellationToken
    )
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(
            FabricLiftHostBudget.Estimate(
                request.Operation,
                recreate: request.Overwrite is not null
            )
        );
        var token = deadline.Token;
        var start = new ProcessStartInfo(_powerShell)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = _scriptDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
        };

        foreach (
            var argument in new[]
            {
                "-NoLogo",
                "-NoProfile",
                "-NonInteractive",
                "-File",
                Path.Combine(_scriptDirectory, EntryPoint),
            }
        )
        {
            start.ArgumentList.Add(argument);
        }

        var input = JsonSerializer.Serialize(request, Json);
        token.ThrowIfCancellationRequested();
        using var process =
            Process.Start(start)
            ?? throw new InvalidOperationException("Windows PowerShell did not start.");
        try
        {
            // Drain both pipes concurrently. Only Fresh has an allowlisted failure record.
            var stdout = process.StandardOutput.ReadToEndAsync(token);
            var freshFailure =
                request.Operation == "fresh"
                    ? FabricLiftFreshFailure.ReadAsync(process.StandardError, token)
                    : null;
            Task stderr =
                freshFailure ?? process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            await Task.WhenAll(
                    stdout,
                    stderr,
                    WriteRequestAsync(process, input, token),
                    process.WaitForExitAsync(token)
                )
                .ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                if (request.Operation == "fresh" && process.ExitCode is 20 or 21)
                {
                    throw new FabricLiftLifecycleRefusal(
                        process.ExitCode == 20
                            ? "Cluster ownership could not be verified; the existing cluster was not changed."
                            : "Cluster configuration mismatch. No changes were made; opt into Overwrite() to recreate an owned cluster."
                    );
                }
                if (
                    process.ExitCode == 1
                    && freshFailure is not null
                    && await freshFailure.ConfigureAwait(false) is { } failure
                )
                {
                    throw failure;
                }
                throw new InvalidOperationException(
                    "Windows PowerShell reported a FabricLift failure."
                );
            }

            return JsonSerializer.Deserialize<FabricLiftProtocol.Response>(
                    await stdout.ConfigureAwait(false),
                    Json
                ) ?? throw new JsonException("Expected a FabricLift response object.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                "Windows PowerShell did not finish within its FabricLift deadline."
            );
        }
        finally
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                    // Process exited between the check and Kill.
                }

                await process.WaitForExitAsync().ConfigureAwait(false);
            }
        }
    }

    private static async Task WriteRequestAsync(
        Process process,
        string input,
        CancellationToken cancellationToken
    )
    {
        using var stdin = process.StandardInput;
        await stdin.WriteAsync(input.AsMemory(), cancellationToken).ConfigureAwait(false);
        await stdin.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private void ExtractScripts()
    {
        var assembly = typeof(FabricLiftProcess).Assembly;
        var foundEntryPoint = false;
        foreach (
            var resource in assembly
                .GetManifestResourceNames()
                .Where(name => name.StartsWith(ScriptPrefix, StringComparison.Ordinal))
        )
        {
            var name = resource[ScriptPrefix.Length..];
            if (
                !name.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase)
                || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_'))
            )
            {
                throw new InvalidOperationException("Invalid embedded FabricLift script name.");
            }

            using var source =
                assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidOperationException(
                    "An embedded FabricLift script is unreadable."
                );
            using var destination = File.Open(
                Path.Combine(_scriptDirectory, name),
                FileMode.CreateNew,
                FileAccess.Write
            );
            source.CopyTo(destination);
            foundEntryPoint |= name == EntryPoint;
        }

        if (!foundEntryPoint)
        {
            throw new InvalidOperationException(
                "The embedded FabricLift.ps1 entry point is missing."
            );
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_scriptDirectory, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Could not clean up the private FabricLift script directory.");
        }
    }
}
