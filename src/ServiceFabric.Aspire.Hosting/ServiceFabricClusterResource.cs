using System.Collections.Immutable;
using Aspire.Hosting.ApplicationModel;

namespace ServiceFabric.Aspire.Hosting;

public sealed class ServiceFabricClusterResource : Resource
{
    internal ServiceFabricClusterResource(
        string name,
        ImmutableArray<ServiceFabricNodeType> nodeTypes
    )
        : base(name)
    {
        NodeTypes = nodeTypes;
    }

    public string Endpoint => "127.0.0.1:19000";
    public ImmutableArray<ServiceFabricNodeType> NodeTypes { get; }
    public ServiceFabricClusterMode Mode { get; private set; }

    /// <summary>Gets the selected dedicated cluster elevation policy. Defaults to no prompt.</summary>
    public ServiceFabricElevationMode ElevationMode { get; private set; }

    internal string? ManifestSha256 { get; private set; }
    internal FabricLiftProtocol.Roots? Roots { get; private set; }
    internal string? DedicatedOverwrite { get; private set; }
    internal List<ServiceFabricNodeResource> Nodes { get; } = [];
    internal List<ServiceFabricApplicationResource> Applications { get; } = [];

    internal void SetDedicatedOverwrite(bool force)
    {
        if (Mode != ServiceFabricClusterMode.Fresh)
        {
            throw new InvalidOperationException("Call UseDedicatedCluster before Overwrite.");
        }

        DedicatedOverwrite = force ? "force" : "configuration";
    }

    internal void SetDedicatedElevation(ServiceFabricElevationMode mode)
    {
        if (Mode != ServiceFabricClusterMode.Fresh)
        {
            throw new InvalidOperationException("Call UseDedicatedCluster before WithElevation.");
        }

        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(
                nameof(mode),
                mode,
                "Select a defined elevation mode."
            );
        }

        ElevationMode = mode;
    }

    internal void SelectMode(
        ServiceFabricClusterMode mode,
        string? pin = null,
        FabricLiftProtocol.Roots? roots = null
    )
    {
        if (Mode != ServiceFabricClusterMode.Observe)
        {
            throw new InvalidOperationException(
                "Select only one Service Fabric operator mode per AppHost."
            );
        }

        ManifestSha256 = pin;
        Roots = roots;
        Mode = mode;
    }
}
