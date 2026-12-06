using System.Text;

namespace ServiceFabric.Aspire.Hosting;

internal sealed class FabricLiftFreshFailure : InvalidOperationException
{
    private FabricLiftFreshFailure(string stage, string category, string script, int line)
        : base(
            $"FabricLift Fresh failed ({stage}; {category}; {script}:{line}). Host state may be partial; no automatic retry."
        ) { }

    internal static async Task<FabricLiftFreshFailure?> ReadAsync(
        TextReader stderr,
        CancellationToken cancellationToken
    )
    {
        // Script writes the record last. Drain all output without retaining unbounded stderr.
        var buffer = new char[512];
        var tail = new StringBuilder(1024);
        var clipped = false;
        while (true)
        {
            var read = await stderr
                .ReadAsync(buffer.AsMemory(), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            var excess = tail.Length + read - tail.Capacity;
            if (excess > 0)
            {
                tail.Remove(0, excess);
                clipped = true;
            }
            tail.Append(buffer, 0, read);
        }

        FabricLiftFreshFailure? failure = null;
        foreach (var record in tail.ToString().Split('\n').Skip(clipped ? 1 : 0))
        {
            var fields = record.TrimEnd('\r').Split(' ');
            if (
                fields is not ["FABRICLIFT-FRESH", var stage, var category, var location]
                || stage
                    is not (
                        "preflight"
                        or "bundle"
                        or "retiring-proof"
                        or "retiring-stop"
                        or "retiring-ports"
                        or "retiring-seal"
                        or "retiring-remove"
                        or "retiring-verify"
                        or "provisioning-preflight"
                        or "provisioning-native"
                        or "provisioning-readiness"
                        or "provisioning-proof"
                    )
                || category
                    is not (
                        "access-denied"
                        or "not-found"
                        or "in-use"
                        or "service-control"
                        or "timeout"
                        or "io"
                        or "proof-refused"
                        or "unexpected"
                    )
                || location.Split(':') is not [var script, var digits]
                || script
                    is not (
                        "FabricLift.ps1"
                        or "FabricLift.Common.ps1"
                        or "FabricLift.Bundle.ps1"
                        or "FabricLift.Dedicated.ps1"
                        or "FabricLift.Operations.ps1"
                        or "FabricLift.NativeFileSystem.ps1"
                    )
                || digits.Length is < 1 or > 6
                || !digits.All(char.IsAsciiDigit)
                || !int.TryParse(digits, out var line)
            )
            {
                continue;
            }

            if (failure is not null)
            {
                return null;
            }
            failure = new FabricLiftFreshFailure(stage, category, script, line);
        }
        return failure;
    }
}
