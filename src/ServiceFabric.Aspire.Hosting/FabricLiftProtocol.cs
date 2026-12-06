using System.Collections.Immutable;

namespace ServiceFabric.Aspire.Hosting;

internal static class FabricLiftProtocol
{
    internal static bool IsSha256(string? hash) =>
        hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit);

    internal static bool IsReceiptId(string? value) =>
        Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty;

    internal static bool IsFreshReceipt(string? manifestSha256, string? generationId) =>
        IsSha256(manifestSha256) && IsReceiptId(generationId);

    internal sealed record Roots(string Work, string Data, string Log);

    internal sealed record Request(
        string Operation,
        string Endpoint,
        ImmutableArray<ServiceFabricNodeType> NodeTypes,
        string? WorkRoot,
        string? DataRoot,
        string? LogRoot,
        string? ManifestSha256,
        string? PackagePath,
        string? ApplicationName,
        IReadOnlyDictionary<string, string>? Parameters,
        IReadOnlyDictionary<string, string>? OwnedDeployments,
        string? Overwrite = null,
        string? GenerationId = null,
        string? PackageSha256 = null,
        bool? SnapshotPackage = null,
        string? PackageTreeSha256 = null
    );

    internal sealed record Response(
        string? Health,
        string? UosHealth,
        Node?[]? Nodes,
        Application?[]? Applications,
        string? ManifestSha256,
        string? BundlePath,
        string? GenerationId = null,
        string? PackageSha256 = null,
        string? PackageTypeName = null,
        string? PackageTypeVersion = null,
        string? PackagePath = null,
        string? PackageTreeSha256 = null
    );

    internal sealed record Node(string? Name, string? NodeType, string? Health, string? Status);

    internal sealed record Application(
        string? Name,
        string? Health,
        Replica?[]? Replicas,
        bool Ready,
        string? DeploymentId
    );

    internal sealed record Replica(string? NodeName, string? ServiceName, string? Status);
}
