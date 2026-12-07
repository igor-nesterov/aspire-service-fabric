using System.Collections.Immutable;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ServiceFabric.Aspire.Hosting;

public static class ServiceFabricHostingExtensions
{
    private static readonly string[] DashboardNodeIcons =
    [
        "Server",
        "Database",
        "Cloud",
        "Desktop",
        "Laptop",
        "Globe",
        "Cube",
        "Home",
    ];

    /// <summary>Registers a local, read-only cluster unless an operator mode is explicitly selected.</summary>
    public static IResourceBuilder<ServiceFabricClusterResource> AddServiceFabricCluster(
        this IDistributedApplicationBuilder builder,
        string name,
        params ServiceFabricNodeType[] nodeTypes
    )
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(nodeTypes);
        GuardResourceName(name);
        if (builder.Resources.OfType<ServiceFabricClusterResource>().Any())
        {
            throw new InvalidOperationException(
                "Only one Service Fabric cluster can use the local gateway in an AppHost."
            );
        }

        if (nodeTypes.Length == 0)
        {
            nodeTypes = [new("Worker")];
        }

        if (nodeTypes.Length > 8)
        {
            throw new ArgumentOutOfRangeException(
                nameof(nodeTypes),
                "At most eight native node types are supported."
            );
        }

        var types = nodeTypes.ToImmutableArray();
        var typeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var type in types)
        {
            if (type is null || !IsFabricName(type.Name) || !typeNames.Add(type.Name))
            {
                throw new ArgumentException(
                    "Native node type names must be valid and unique ignoring case.",
                    nameof(nodeTypes)
                );
            }

            if (type.Count is < 1 or > 3)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(nodeTypes),
                    "Each native node type must have one to three nodes."
                );
            }
        }

        var cluster = new ServiceFabricClusterResource(name, types);
        var nodeIndex = 0;
        var nodeTypeIndex = 0;
        foreach (var type in types)
        {
            var iconName = DashboardNodeIcons[nodeTypeIndex++];
            for (var slot = 1; slot <= type.Count; slot++)
            {
                var nodeName = FormattableString.Invariant(
                    $"{name}-node-{++nodeIndex} | {type.Name}"
                );
                GuardAvailableName(builder, nodeName);
                cluster.Nodes.Add(
                    new ServiceFabricNodeResource(
                        nodeName,
                        type.Name,
                        slot,
                        iconName,
                        IconVariant.Filled
                    )
                );
            }
        }

        GuardAvailableName(builder, name);
        var resource = builder
            .AddResource(cluster)
            .ExcludeFromManifest()
            .WithInitialState(
                FabricLiftNotifications.Initial(
                    "Service Fabric cluster",
                    new("Endpoint", cluster.Endpoint)
                )
            );
        foreach (var node in cluster.Nodes)
        {
            builder
                .AddResource(node)
                .WithParentRelationship(cluster)
                .ExcludeFromManifest()
                .WithInitialState(
                    FabricLiftNotifications.Initial(
                        "Service Fabric node",
                        new("Node type", node.NodeType),
                        node.IconName,
                        node.IconVariant
                    )
                );
        }

        if (builder.ExecutionContext.IsRunMode)
        {
            builder.Services.AddSingleton(
                new FabricLiftElevationStartup.Settings(cluster, builder.AppHostAssembly)
            );
            builder.Services.AddHostedService<FabricLiftElevationStartup>();

            var initialized = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            builder.Eventing.Subscribe<AfterResourcesCreatedEvent>(
                (_, _) =>
                {
                    initialized.TrySetResult();
                    return Task.CompletedTask;
                }
            );
            builder.Services.AddSingleton<IHostedService>(services => new FabricLiftWorker(
                cluster,
                initialized.Task,
                services.GetRequiredService<ResourceNotificationService>(),
                services.GetRequiredService<ILogger<FabricLiftWorker>>()
            ));
        }

        return resource;
    }

    /// <summary>Allows application deployment to an existing cluster only with the supplied manifest SHA-256 pin.</summary>
    public static IResourceBuilder<ServiceFabricClusterResource> UseExistingCluster(
        this IResourceBuilder<ServiceFabricClusterResource> cluster,
        string manifestSha256
    )
    {
        ArgumentNullException.ThrowIfNull(cluster);
        if (!FabricLiftProtocol.IsSha256(manifestSha256))
        {
            throw new ArgumentException(
                "A 64-digit hexadecimal manifest SHA-256 pin is required.",
                nameof(manifestSha256)
            );
        }

        cluster.Resource.SelectMode(ServiceFabricClusterMode.Existing, pin: manifestSha256);
        return cluster;
    }

    /// <summary>Opts into provisioning on a dedicated machine, using three dedicated, nonoverlapping local directories.</summary>
    public static IResourceBuilder<ServiceFabricClusterResource> UseDedicatedCluster(
        this IResourceBuilder<ServiceFabricClusterResource> cluster,
        string workRoot,
        string dataRoot,
        string logRoot
    )
    {
        ArgumentNullException.ThrowIfNull(cluster);
        var roots = GetRoots(workRoot, dataRoot, logRoot);
        // Standalone SF accepts up to 80 characters for FabricDataRoot. Reserve
        // the separator and 32-character generation ID for both native roots.
        CheckNativeBase(roots.Data, nameof(dataRoot));
        CheckNativeBase(roots.Log, nameof(logRoot));
        cluster.Resource.SelectMode(ServiceFabricClusterMode.Fresh, roots: roots);
        return cluster;

        static void CheckNativeBase(string path, string parameter)
        {
            if (path.Length > 47)
            {
                throw new ArgumentException(
                    "Dedicated data and log bases must be at most 47 characters.",
                    parameter
                );
            }
        }
    }

    /// <summary>Generates a configuration bundle without bringing up or deploying to a cluster.</summary>
    public static IResourceBuilder<ServiceFabricClusterResource> GenerateConfigurationBundle(
        this IResourceBuilder<ServiceFabricClusterResource> cluster,
        string workRoot,
        string dataRoot,
        string logRoot
    )
    {
        ArgumentNullException.ThrowIfNull(cluster);
        cluster.Resource.SelectMode(
            ServiceFabricClusterMode.Bundle,
            roots: GetRoots(workRoot, dataRoot, logRoot)
        );
        return cluster;
    }

    /// <summary>Registers an existing package and its original Fabric URI; parameters are forwarded only on explicit deployment.</summary>
    public static IResourceBuilder<ServiceFabricApplicationResource> AddServiceFabricApplication(
        this IResourceBuilder<ServiceFabricClusterResource> cluster,
        string name,
        string applicationName,
        string packagePath,
        IReadOnlyDictionary<string, string>? parameters = null
    )
    {
        ArgumentNullException.ThrowIfNull(cluster);
        ArgumentException.ThrowIfNullOrWhiteSpace(packagePath);
        return AddApplication(
            cluster,
            name,
            applicationName,
            parameters,
            new ServiceFabricApplicationResource.PrebuiltPackage(
                Path.GetFullPath(packagePath, cluster.ApplicationBuilder.AppHostDirectory)
            )
        );
    }

    /// <summary>Registers a Service Fabric project to package only when deployment is enabled.</summary>
    public static IResourceBuilder<ServiceFabricApplicationResource> AddServiceFabricProject(
        this IResourceBuilder<ServiceFabricClusterResource> cluster,
        string name,
        string applicationName,
        string projectPath,
        IReadOnlyDictionary<string, string>? parameters = null,
        string configuration = "Release"
    )
    {
        ArgumentNullException.ThrowIfNull(cluster);
        FabricLiftProject.CheckConfiguration(configuration);
        return AddApplication(
            cluster,
            name,
            applicationName,
            parameters,
            new ServiceFabricApplicationResource.Project(
                FabricLiftProject.Normalize(
                    projectPath,
                    cluster.ApplicationBuilder.AppHostDirectory
                ),
                configuration
            )
        );
    }

    private static IResourceBuilder<ServiceFabricApplicationResource> AddApplication(
        IResourceBuilder<ServiceFabricClusterResource> cluster,
        string name,
        string applicationName,
        IReadOnlyDictionary<string, string>? parameters,
        ServiceFabricApplicationResource.ApplicationSource source
    )
    {
        GuardResourceName(name);
        const string prefix = "fabric:/";
        if (
            applicationName is null
            || !applicationName.StartsWith(prefix, StringComparison.Ordinal)
            || !IsFabricName(applicationName[prefix.Length..])
        )
        {
            throw new ArgumentException(
                "Use a single Fabric URI segment, for example fabric:/Guest.",
                nameof(applicationName)
            );
        }

        GuardAvailableName(cluster.ApplicationBuilder, name);
        if (
            cluster.Resource.Applications.Any(app =>
                string.Equals(
                    app.ApplicationName,
                    applicationName,
                    StringComparison.OrdinalIgnoreCase
                )
            )
        )
        {
            throw new ArgumentException(
                "The Fabric application URI is already registered.",
                nameof(applicationName)
            );
        }

        var copiedParameters = ImmutableDictionary.CreateBuilder<string, string>(
            StringComparer.OrdinalIgnoreCase
        );
        if (parameters is not null)
        {
            foreach (var (key, value) in parameters)
            {
                if (
                    string.IsNullOrWhiteSpace(key)
                    || value is null
                    || !copiedParameters.TryAdd(key, value)
                )
                {
                    throw new ArgumentException(
                        "Parameters need unique names ignoring case and non-null values.",
                        nameof(parameters)
                    );
                }
            }
        }

        var application = new ServiceFabricApplicationResource(
            name,
            applicationName,
            source,
            copiedParameters.ToImmutable()
        );
        var resource = cluster
            .ApplicationBuilder.AddResource(application)
            .WithParentRelationship(cluster.Resource)
            .ExcludeFromManifest()
            .WithInitialState(
                FabricLiftNotifications.Initial(
                    "Service Fabric application",
                    new("Application", application.ApplicationName)
                )
            );
        cluster.Resource.Applications.Add(application);
        return resource;
    }

    private static bool IsFabricName(string? name) =>
        name is { Length: > 0 and <= 63 }
        && char.IsAsciiLetter(name[0])
        && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static void GuardResourceName(string name)
    {
        if (
            name is not { Length: > 0 and <= 55 }
            || !char.IsAsciiLetter(name[0])
            || !char.IsAsciiLetterOrDigit(name[^1])
            || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')
        )
        {
            throw new ArgumentException(
                "Use an Aspire resource name starting with a letter and containing letters, digits or dashes.",
                nameof(name)
            );
        }
    }

    private static void GuardAvailableName(IDistributedApplicationBuilder builder, string name)
    {
        if (
            builder.Resources.Any(resource =>
                string.Equals(resource.Name, name, StringComparison.OrdinalIgnoreCase)
            )
        )
        {
            throw new ArgumentException(
                "An Aspire resource with this name already exists.",
                nameof(name)
            );
        }
    }

    private static FabricLiftProtocol.Roots GetRoots(
        string workRoot,
        string dataRoot,
        string logRoot
    )
    {
        var work = FullDirectory(workRoot, nameof(workRoot));
        var data = FullDirectory(dataRoot, nameof(dataRoot));
        var log = FullDirectory(logRoot, nameof(logRoot));

        if (Overlaps(work, data) || Overlaps(work, log) || Overlaps(data, log))
        {
            throw new ArgumentException(
                "Work, data and log roots must be distinct and may not contain each other."
            );
        }

        return new(work, data, log);

        static string FullDirectory(string path, string parameter)
        {
            if (
                string.IsNullOrWhiteSpace(path)
                || !Path.IsPathFullyQualified(path)
                || (
                    OperatingSystem.IsWindows()
                    && (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':')
                )
            )
            {
                throw new ArgumentException("Use an absolute local directory path.", parameter);
            }

            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (full == Path.GetPathRoot(full))
            {
                throw new ArgumentException(
                    "A drive root is not a dedicated directory.",
                    parameter
                );
            }

            return full;
        }

        static bool Overlaps(string left, string right) =>
            left.Equals(right, StringComparison.OrdinalIgnoreCase)
            || left.StartsWith(
                right + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase
            )
            || right.StartsWith(
                left + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase
            );
    }
}
