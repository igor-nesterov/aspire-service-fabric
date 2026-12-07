using Aspire.Hosting.ApplicationModel;

namespace ServiceFabric.Aspire.Hosting;

public static class ServiceFabricDedicatedExtensions
{
    /// <summary>
    /// Replaces a healthy, proven FabricLift dedicated cluster when its cluster configuration changes.
    /// </summary>
    /// <param name="cluster">Cluster already configured with UseDedicatedCluster.</param>
    /// <param name="force">Replace the proven generation even when cluster configuration is unchanged.</param>
    public static IResourceBuilder<ServiceFabricClusterResource> Overwrite(
        this IResourceBuilder<ServiceFabricClusterResource> cluster,
        bool force = false
    )
    {
        ArgumentNullException.ThrowIfNull(cluster);
        cluster.Resource.SetDedicatedOverwrite(force);
        return cluster;
    }

    /// <summary>Selects the elevation policy after <c>UseDedicatedCluster</c>. This call never prompts.</summary>
    /// <param name="cluster">Cluster already configured for dedicated mode.</param>
    /// <param name="mode">Elevation policy to use when starting the AppHost.</param>
    public static IResourceBuilder<ServiceFabricClusterResource> WithElevation(
        this IResourceBuilder<ServiceFabricClusterResource> cluster,
        ServiceFabricElevationMode mode
    )
    {
        ArgumentNullException.ThrowIfNull(cluster);
        cluster.Resource.SetDedicatedElevation(mode);
        return cluster;
    }
}
