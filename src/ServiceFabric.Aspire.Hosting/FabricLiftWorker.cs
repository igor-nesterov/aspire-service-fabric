using System.Runtime.Versioning;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ServiceFabric.Aspire.Hosting;

internal sealed class FabricLiftWorker(
    ServiceFabricClusterResource cluster,
    Task resourcesCreated,
    ResourceNotificationService notifications,
    ILogger logger,
    Func<bool>? hasAdministratorRights = null
) : BackgroundService
{
    private const string DedicatedElevationRequired =
        "FabricLift dedicated mode requires an elevated AppHost, including when reusing a cluster. "
        + "Start AppHost from an Administrator terminal. This worker will not prompt. "
        + "No package work or cluster changes occurred.";

    private readonly FabricLiftNotifications _state = new(notifications);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await resourcesCreated.WaitAsync(stoppingToken).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows())
            {
                await PublishClusterFailureAsync(
                        "FabricLift requires Windows PowerShell 5.1 and a local Service Fabric installation."
                    )
                    .ConfigureAwait(false);
                return;
            }

            if (
                cluster.Mode == ServiceFabricClusterMode.Fresh
                && !(
                    hasAdministratorRights?.Invoke()
                    ?? FabricLiftElevationStartup.HasEffectiveAdministratorRights()
                )
            )
            {
                logger.LogWarning("{Reason}", DedicatedElevationRequired);
                await PublishClusterFailureAsync(DedicatedElevationRequired).ConfigureAwait(false);
                return;
            }

            await RunAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping AppHost stops observation, not Service Fabric.
        }
        catch (FabricLiftLifecycleRefusal refusal)
        {
            logger.LogWarning("FabricLift: {Reason}", refusal.Message);
            await PublishClusterFailureAsync(refusal.Message).ConfigureAwait(false);
        }
        catch (FabricLiftFreshFailure failure)
        {
            logger.LogWarning("FabricLift: {Reason}", failure.Message);
            await PublishClusterFailureAsync(failure.Message).ConfigureAwait(false);
        }
        catch (FabricLiftPreparationFailure failure)
        {
            logger.LogWarning("FabricLift: {Reason}", failure.Message);
            await PublishClusterFailureAsync(failure.Message).ConfigureAwait(false);
        }
        catch (Exception exception) when (FabricLiftProcess.IsFailure(exception))
        {
            logger.LogWarning(
                "FabricLift setup failed. Check the Windows prerequisites, selected cluster mode and SDK installation."
            );
            await PublishClusterFailureAsync(
                    "FabricLift setup failed. No setup or deployment step will be retried automatically."
                )
                .ConfigureAwait(false);
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task RunAsync(CancellationToken token)
    {
        await _state.PublishStartingAsync(cluster).ConfigureAwait(false);
        using var process = new FabricLiftProcess(logger);
        if (cluster.Mode == ServiceFabricClusterMode.Bundle)
        {
            var bundle = await process.InvokeAsync(Request("bundle"), token).ConfigureAwait(false);
            if (
                !FabricLiftProtocol.IsSha256(bundle.ManifestSha256)
                || string.IsNullOrWhiteSpace(bundle.BundlePath)
            )
            {
                throw new InvalidOperationException("FabricLift did not return bundle metadata.");
            }

            await _state.PublishBundleAsync(cluster, bundle).ConfigureAwait(false);
            return;
        }

        // Project-backed runs finish every build and offline validation before touching the cluster.
        var prepared = await FabricLiftPreparation
            .PrepareAsync(cluster, process, token)
            .ConfigureAwait(false);
        var pin = cluster.ManifestSha256;
        string? generationId = null;
        if (cluster.Mode == ServiceFabricClusterMode.Fresh)
        {
            var fresh = await process.InvokeAsync(Request("fresh"), token).ConfigureAwait(false);
            pin = fresh.ManifestSha256;
            generationId = fresh.GenerationId;
            if (!FabricLiftProtocol.IsFreshReceipt(pin, generationId))
            {
                throw new InvalidOperationException(
                    "FabricLift did not return a verifiable fresh receipt. Deployment is blocked."
                );
            }
        }

        var canDeploy =
            (cluster.Mode is ServiceFabricClusterMode.Fresh or ServiceFabricClusterMode.Existing)
            && FabricLiftProtocol.IsSha256(pin);
        var pendingDeployment = canDeploy && cluster.Applications.Count != 0;
        var failedDeployments = new HashSet<ServiceFabricApplicationResource>();
        var ownedDeployments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in cluster.Applications)
        {
            await _state.PublishWaitingAsync(app).ConfigureAwait(false);
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            FabricLiftProtocol.Response? observation = null;
            try
            {
                observation = await process
                    .InvokeAsync(
                        Request(
                            "observe",
                            pin,
                            ownedDeployments: ownedDeployments.Count == 0 ? null : ownedDeployments,
                            generationId: generationId
                        ),
                        token
                    )
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (FabricLiftProcess.IsFailure(exception))
            {
                logger.LogDebug(
                    "FabricLift could not observe the local cluster. Observation will retry."
                );
            }

            var observed =
                observation ?? new FabricLiftProtocol.Response(null, null, null, null, null, null);
            var clusterReady = await _state
                .PublishTopologyAsync(cluster, observed, pin)
                .ConfigureAwait(false);
            if (pendingDeployment)
            {
                if (!clusterReady)
                {
                    continue;
                }

                foreach (var app in cluster.Applications)
                {
                    token.ThrowIfCancellationRequested();
                    await _state.PublishStartingAsync(app).ConfigureAwait(false);
                    try
                    {
                        var deployment = await process
                            .InvokeAsync(
                                Request(
                                    "deploy",
                                    pin,
                                    app,
                                    generationId: generationId,
                                    prepared: prepared.GetValueOrDefault(app)
                                ),
                                token
                            )
                            .ConfigureAwait(false);
                        if (
                            !string.Equals(
                                deployment.ManifestSha256,
                                pin,
                                StringComparison.OrdinalIgnoreCase
                            )
                            || deployment.Applications
                                is not [FabricLiftProtocol.Application application]
                            || !string.Equals(
                                application.Name,
                                app.ApplicationName,
                                StringComparison.Ordinal
                            )
                            || application.DeploymentId is not string deploymentId
                            || !FabricLiftProtocol.IsReceiptId(deploymentId)
                        )
                        {
                            throw new InvalidOperationException(
                                "FabricLift did not confirm deployment ownership."
                            );
                        }

                        // Submission succeeded even if placement timed out. Poll ownership and readiness without redeploying.
                        ownedDeployments.Add(app.ApplicationName, deploymentId);
                    }
                    catch (Exception exception) when (FabricLiftProcess.IsFailure(exception))
                    {
                        failedDeployments.Add(app);
                        await _state
                            .PublishFailureAsync(
                                app,
                                "Deployment failed; verify manifest pin, package and placement."
                            )
                            .ConfigureAwait(false);
                    }
                }

                pendingDeployment = false;
                continue;
            }

            foreach (var app in cluster.Applications.Where(app => !failedDeployments.Contains(app)))
            {
                ownedDeployments.TryGetValue(app.ApplicationName, out var deploymentId);
                await _state
                    .PublishApplicationAsync(app, observed, clusterReady, deploymentId)
                    .ConfigureAwait(false);
            }
        } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
    }

    private FabricLiftProtocol.Request Request(
        string operation,
        string? pin = null,
        ServiceFabricApplicationResource? app = null,
        IReadOnlyDictionary<string, string>? ownedDeployments = null,
        string? generationId = null,
        FabricLiftPreparation.PreparedApplication? prepared = null
    ) =>
        new(
            operation,
            cluster.Endpoint,
            cluster.NodeTypes,
            cluster.Roots?.Work,
            cluster.Roots?.Data,
            cluster.Roots?.Log,
            pin,
            prepared?.PackagePath
                ?? (app?.Source as ServiceFabricApplicationResource.PrebuiltPackage)?.Path,
            app?.ApplicationName,
            app?.Parameters,
            ownedDeployments,
            operation == "fresh" ? cluster.DedicatedOverwrite : null,
            generationId,
            prepared?.PackageSha256,
            PackageTreeSha256: prepared?.PackageTreeSha256
        );

    private async Task PublishClusterFailureAsync(string reason)
    {
        foreach (var resource in cluster.Nodes.Cast<IResource>().Concat(cluster.Applications))
        {
            await _state.PublishFailureAsync(resource, reason).ConfigureAwait(false);
        }

        await _state.PublishFailureAsync(cluster, reason).ConfigureAwait(false);
    }
}
