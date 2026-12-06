using System.Runtime.Versioning;
using System.Xml;

namespace ServiceFabric.Aspire.Hosting;

internal static class FabricLiftPreparation
{
    internal sealed record PreparedApplication(
        string PackagePath,
        string PackageSha256,
        string PackageTreeSha256,
        string TypeName
    );

    [SupportedOSPlatform("windows")]
    internal static async Task<
        Dictionary<ServiceFabricApplicationResource, PreparedApplication>
    > PrepareAsync(
        ServiceFabricClusterResource cluster,
        FabricLiftProcess process,
        CancellationToken token
    )
    {
        var prepared = new Dictionary<ServiceFabricApplicationResource, PreparedApplication>();
        if (
            cluster.Mode
            is not (ServiceFabricClusterMode.Existing or ServiceFabricClusterMode.Fresh)
        )
        {
            return prepared;
        }

        if (cluster.Mode == ServiceFabricClusterMode.Fresh && cluster.Roots is { } roots)
        {
            foreach (var app in cluster.Applications)
            {
                token.ThrowIfCancellationRequested();
                var source = app.Source.Path;
                if (
                    app.Source is ServiceFabricApplicationResource.Project
                    && (
                        Contains(roots.Work, source)
                        || Contains(roots.Data, source)
                        || Contains(roots.Log, source)
                    )
                )
                {
                    throw Failed(
                        app,
                        "Keep project inputs outside dedicated work, data and log roots."
                    );
                }

                if (
                    app.Source is ServiceFabricApplicationResource.PrebuiltPackage
                    && OverlapsDedicatedState(roots, source)
                )
                {
                    throw Failed(
                        app,
                        "Keep prebuilt package inputs separate from dedicated data, log and generated work state."
                    );
                }
            }
        }

        // Prebuilt-only runs retain native validation at deployment, not before Fresh preflight.
        if (
            !cluster.Applications.Any(app => app.Source is ServiceFabricApplicationResource.Project)
        )
        {
            return prepared;
        }

        var sources = new Dictionary<ServiceFabricApplicationResource, string>();
        var builds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in cluster.Applications)
        {
            token.ThrowIfCancellationRequested();
            if (app.Source is not ServiceFabricApplicationResource.Project project)
            {
                sources.Add(app, app.Source.Path);
                continue;
            }

            var key = $"{project.Path}|{project.Configuration}";
            if (!builds.TryGetValue(key, out var output))
            {
                try
                {
                    output = process.NewPackageOutput();
                    await FabricLiftProject
                        .PackageAsync(project.Path, project.Configuration, output, token)
                        .ConfigureAwait(false);
                }
                catch (FabricLiftPreparationFailure failure)
                {
                    throw Failed(app, failure.Message);
                }
                catch (Exception exception)
                    when (FabricLiftProcess.IsFailure(exception) || exception is XmlException)
                {
                    throw Failed(
                        app,
                        "Check local project files, reparse points and the MSBuild installation."
                    );
                }

                builds.Add(key, output);
            }

            sources.Add(app, output);
        }

        var typeNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in cluster.Applications)
        {
            token.ThrowIfCancellationRequested();
            var path = sources[app];
            var snapshot = app.Source is ServiceFabricApplicationResource.PrebuiltPackage;
            PreparedApplication receipt;
            try
            {
                var validation = await process
                    .InvokeAsync(
                        new(
                            "validate",
                            cluster.Endpoint,
                            cluster.NodeTypes,
                            null,
                            null,
                            null,
                            null,
                            path,
                            app.ApplicationName,
                            app.Parameters,
                            null,
                            SnapshotPackage: snapshot ? true : null
                        ),
                        token
                    )
                    .ConfigureAwait(false);
                var typeVersion = validation.PackageTypeVersion;
                var validatedPath = snapshot ? validation.PackagePath : path;
                if (
                    validation.PackageSha256 is not { } hash
                    || !FabricLiftProtocol.IsSha256(hash)
                    || validation.PackageTreeSha256 is not { } treeHash
                    || !FabricLiftProtocol.IsSha256(treeHash)
                    || validation.PackageTypeName is not { } typeName
                    || string.IsNullOrWhiteSpace(typeName)
                    || string.IsNullOrWhiteSpace(typeVersion)
                    || validatedPath is null
                    || (snapshot && !process.OwnsPackageSnapshot(validatedPath))
                )
                {
                    throw new InvalidOperationException("Package validation receipt is absent.");
                }

                receipt = new(validatedPath, hash, treeHash, typeName);
            }
            catch (TimeoutException)
            {
                throw Failed(app, "Offline Service Fabric package validation timed out.");
            }
            catch (Exception exception) when (FabricLiftProcess.IsFailure(exception))
            {
                throw Failed(
                    app,
                    "Offline validation failed. Check package contents, declared parameters and the pinned SDK."
                );
            }

            // Deploy reserves the entire Store/<typeName> directory, even across versions.
            if (!typeNames.Add(receipt.TypeName))
            {
                throw Failed(app, "Use a distinct application type name for each application.");
            }

            prepared.Add(app, receipt);
        }

        return prepared;
    }

    private static bool OverlapsDedicatedState(FabricLiftProtocol.Roots roots, string source)
    {
        // A package can live beside, but must not be inside or contain, native generated state.
        return Contains(source, roots.Work)
            || Overlaps(roots.Data, source)
            || Overlaps(roots.Log, source)
            || Contains(Path.Combine(roots.Work, "FabricLiftBundles"), source)
            || Contains(Path.Combine(roots.Work, "FabricLiftGenerations"), source)
            || Contains(Path.Combine(roots.Work, "FabricLiftPackages"), source)
            || Contains(Path.Combine(roots.Work, "FabricLiftDeployments"), source);
    }

    private static bool Overlaps(string left, string right) =>
        Contains(left, right) || Contains(right, left);

    private static bool Contains(string root, string source)
    {
        root = Path.TrimEndingDirectorySeparator(root);
        source = Path.TrimEndingDirectorySeparator(source);
        return source.Equals(root, StringComparison.OrdinalIgnoreCase)
            || source.StartsWith(
                Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase
            );
    }

    private static FabricLiftPreparationFailure Failed(
        ServiceFabricApplicationResource app,
        string reason
    )
    {
        // Project registration already restricts both values to safe characters.
        var source = app.Source is ServiceFabricApplicationResource.Project project
            ? $" ({Path.GetFileName(project.Path)}, configuration '{project.Configuration}')"
            : "";
        return new(
            $"Package preparation for '{app.Name}'{source} failed. {reason} Cluster was not changed."
        );
    }
}
