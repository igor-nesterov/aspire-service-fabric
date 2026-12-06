using Aspire.Hosting.ApplicationModel;

namespace ServiceFabric.Aspire.Hosting;

internal sealed class FabricLiftNotifications(ResourceNotificationService notifications)
{
    internal static CustomResourceSnapshot Initial(
        string type,
        ResourcePropertySnapshot property,
        string? iconName = null,
        IconVariant? iconVariant = null
    ) =>
        new()
        {
            ResourceType = type,
            Properties = [property],
            State = new(KnownResourceStates.NotStarted, KnownResourceStateStyles.Info),
            IconName = iconName,
            IconVariant = iconVariant,
        };

    internal Task PublishStartingAsync(IResource resource) =>
        SetAsync(resource, KnownResourceStates.Starting, KnownResourceStateStyles.Info);

    internal Task PublishWaitingAsync(ServiceFabricApplicationResource application) =>
        SetAsync(
            application,
            KnownResourceStates.Waiting,
            KnownResourceStateStyles.Info,
            new ResourcePropertySnapshot("Application", application.ApplicationName)
        );

    internal Task PublishFailureAsync(IResource resource, string reason) =>
        SetAsync(
            resource,
            KnownResourceStates.FailedToStart,
            KnownResourceStateStyles.Error,
            new ResourcePropertySnapshot("Reason", reason)
        );

    internal Task PublishBundleAsync(
        ServiceFabricClusterResource cluster,
        FabricLiftProtocol.Response response
    ) =>
        SetAsync(
            cluster,
            KnownResourceStates.Finished,
            KnownResourceStateStyles.Success,
            new("Bundle", response.BundlePath),
            new("Manifest SHA-256", response.ManifestSha256)
        );

    internal async Task<bool> PublishTopologyAsync(
        ServiceFabricClusterResource cluster,
        FabricLiftProtocol.Response response,
        string? expectedPin
    )
    {
        var pinMatches = expectedPin is null || Same(response.ManifestSha256, expectedPin);
        var nodes = (response.Nodes ?? []).OfType<FabricLiftProtocol.Node>().ToArray();
        var countMatches =
            response.Nodes?.Length == cluster.Nodes.Count && nodes.Length == cluster.Nodes.Count;
        var namedNodes = nodes
            .Where(node => !string.IsNullOrWhiteSpace(node.Name))
            .ToLookup(node => node.Name, StringComparer.OrdinalIgnoreCase);
        var topologyReady = countMatches && namedNodes.Count == nodes.Length && nodes.All(IsReady);

        foreach (var type in cluster.NodeTypes)
        {
            var observed = nodes
                .Where(node => Same(node.NodeType, type.Name))
                .OrderBy(node => node.Name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            topologyReady &= observed.Length == type.Count;
            foreach (var slot in cluster.Nodes.Where(node => Same(node.NodeType, type.Name)))
            {
                var node = observed.ElementAtOrDefault(slot.Slot - 1);
                var ready =
                    pinMatches
                    && node is not null
                    && namedNodes[node.Name].Count() == 1
                    && IsReady(node);
                await SetHealthAsync(
                        slot,
                        ready,
                        new("Node type", slot.NodeType),
                        new("Observed node", node?.Name ?? "Not observed"),
                        new("Health", DisplayHealth(node?.Health))
                    )
                    .ConfigureAwait(false);
            }
        }

        var clusterReady =
            pinMatches && topologyReady && IsOk(response.Health) && IsOk(response.UosHealth);
        await SetHealthAsync(
                cluster,
                clusterReady,
                new("Endpoint", cluster.Endpoint),
                new("Cluster health", DisplayHealth(response.Health)),
                new("UOS health", DisplayHealth(response.UosHealth)),
                new("Expected nodes", cluster.Nodes.Count),
                new("Observed nodes", nodes.Length)
            )
            .ConfigureAwait(false);
        return clusterReady;
    }

    internal Task PublishApplicationAsync(
        ServiceFabricApplicationResource app,
        FabricLiftProtocol.Response response,
        bool clusterReady,
        string? expectedDeploymentId
    )
    {
        var matches = (response.Applications ?? [])
            .OfType<FabricLiftProtocol.Application>()
            .Where(application => Same(application.Name, app.ApplicationName))
            .Take(2)
            .ToArray();
        var application =
            matches.Length == 1
            && (
                expectedDeploymentId is null
                || string.Equals(
                    matches[0].DeploymentId,
                    expectedDeploymentId,
                    StringComparison.Ordinal
                )
            )
                ? matches[0]
                : null;
        var replicas = application?.Replicas ?? [];
        var knownNodes = (response.Nodes ?? [])
            .OfType<FabricLiftProtocol.Node>()
            .Where(node => !string.IsNullOrWhiteSpace(node.Name))
            .Select(node => node.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var placed = replicas
            .OfType<FabricLiftProtocol.Replica>()
            .Where(replica =>
                !string.IsNullOrWhiteSpace(replica.ServiceName)
                && knownNodes.Contains(replica.NodeName)
            )
            .ToArray();
        var readyReplicas = placed.Count(replica => Same(replica.Status, "Ready"));
        return SetHealthAsync(
            app,
            clusterReady
                && application is { Ready: true }
                && IsOk(application.Health)
                && readyReplicas > 0,
            new("Application", app.ApplicationName),
            new("Health", DisplayHealth(application?.Health)),
            new("Ready replicas", readyReplicas),
            new("Placed replicas", placed.Length),
            new(
                "Placement",
                string.Join(
                    ", ",
                    placed.Select(replica => $"{replica.ServiceName} @ {replica.NodeName}")
                )
            )
        );
    }

    private Task SetHealthAsync(
        IResource resource,
        bool healthy,
        params ResourcePropertySnapshot[] properties
    ) =>
        SetAsync(
            resource,
            healthy ? KnownResourceStates.Running : KnownResourceStates.RuntimeUnhealthy,
            healthy ? KnownResourceStateStyles.Success : KnownResourceStateStyles.Warn,
            properties
        );

    private Task SetAsync(
        IResource resource,
        string state,
        string style,
        params ResourcePropertySnapshot[] properties
    ) =>
        notifications.PublishUpdateAsync(
            resource,
            snapshot =>
                snapshot with
                {
                    State = new(state, style),
                    Properties = properties.Length == 0 ? snapshot.Properties : [.. properties],
                }
        );

    private static bool Same(string? value, string expected) =>
        string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);

    private static bool IsReady(FabricLiftProtocol.Node node) =>
        IsOk(node.Health) && Same(node.Status, "Up");

    private static bool IsOk(string? health) => Same(health, "Ok");

    private static string DisplayHealth(string? health) =>
        IsOk(health) ? "Ok"
        : Same(health, "Warning") ? "Warning"
        : Same(health, "Error") ? "Error"
        : "Unknown";
}
