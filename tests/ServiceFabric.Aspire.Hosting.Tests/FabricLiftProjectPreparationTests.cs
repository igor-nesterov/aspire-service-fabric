using System.Collections;
using System.IO.Compression;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ServiceFabric.Aspire.Hosting.Tests;

[TestClass]
public sealed class FabricLiftProjectPreparationTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    [TestMethod]
    [TestCategory("Portable")]
    [DoNotParallelize]
    public async Task ObserveModeWorkerWithMissingProjectNeverPackagesAndReachesRunning()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var missingProject = Path.Combine(harness.RootDirectory, "MissingApp", "Missing.sfproj");
        var mutationLog = Path.Combine(harness.RootDirectory, "mutations.log");
        var modulesRoot = WriteMockServiceFabricModule(
            harness.RootDirectory,
            BuildHealthyObserveModule(mutationLog)
        );
        var originalPsModulePath = Environment.GetEnvironmentVariable("PSModulePath");

        ServiceProvider? provider = null;
        IHostedService? worker = null;
        try
        {
            PrependPsModulePath(modulesRoot, originalPsModulePath);
            var builder = DistributedApplication.CreateBuilder(
                new DistributedApplicationOptions { DisableDashboard = true }
            );
            var cluster = builder.AddServiceFabricCluster(
                "fabric",
                new ServiceFabricNodeType("Worker", 1)
            );
            cluster.AddServiceFabricProject(
                "guest",
                "fabric:/FabricLiftGuest",
                missingProject,
                new Dictionary<string, string> { ["GuestPlacement"] = "NodeTypeName == Worker" }
            );

            provider = builder.Services.BuildServiceProvider();
            var notifications = provider.GetRequiredService<ResourceNotificationService>();
            var model =
                provider.GetService<DistributedApplicationModel>()
                ?? new DistributedApplicationModel(builder.Resources);
            worker = CreateWorker(builder, provider);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await builder
                .Eventing.PublishAsync(new AfterResourcesCreatedEvent(provider, model), cts.Token)
                .ConfigureAwait(false);
            await worker.StartAsync(cts.Token).ConfigureAwait(false);

            await notifications
                .WaitForResourceAsync("fabric", [KnownResourceStates.Running], cts.Token)
                .ConfigureAwait(false);
            await notifications
                .WaitForResourceAsync("guest", [KnownResourceStates.Running], cts.Token)
                .ConfigureAwait(false);

            Assert.IsFalse(Directory.Exists(Path.GetDirectoryName(missingProject)!));
            Assert.IsFalse(File.Exists(mutationLog));
        }
        finally
        {
            if (worker is not null)
            {
                await worker.StopAsync(CancellationToken.None).ConfigureAwait(false);
            }

            if (provider is not null)
            {
                await provider.DisposeAsync().ConfigureAwait(false);
            }

            Environment.SetEnvironmentVariable("PSModulePath", originalPsModulePath);
        }
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    public async Task BundleModeWorkerWithProjectGeneratesBundleWithoutRunningProjectBuildOrPublish()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var workspace = CopyCleanSampleWorkspace(harness.RootDirectory, "bundle-clean");
        var (work, data, log) = harness.CreateIsolatedRoots("bundle-roots");
        var builder = DistributedApplication.CreateBuilder(
            new DistributedApplicationOptions { DisableDashboard = true }
        );
        var cluster = builder
            .AddServiceFabricCluster(
                "fabric",
                new ServiceFabricNodeType("Primary", 1),
                new ServiceFabricNodeType("Worker", 1)
            )
            .GenerateConfigurationBundle(work, data, log);
        cluster.AddServiceFabricProject(
            "guest",
            "fabric:/FabricLiftGuest",
            workspace.GuestProjectPath,
            new Dictionary<string, string> { ["GuestPlacement"] = "NodeTypeName == Worker" }
        );

        var states = await RunWorkerUntilTerminalClusterAsync(builder, "fabric");

        Assert.AreEqual(KnownResourceStates.Finished, states.Cluster.Snapshot.State?.Text);
        Assert.IsFalse(states.Resources.ContainsKey("guest"));
        var bundlePath = GetPropertyText(states.Cluster.Snapshot, "Bundle");
        Assert.IsTrue(File.Exists(Path.Combine(bundlePath, "OperatorPin.json")));
        Assert.IsTrue(File.Exists(Path.Combine(bundlePath, "ClusterManifest.xml")));
        Assert.IsFalse(
            Directory.Exists(
                Path.Combine(Path.GetDirectoryName(workspace.GuestProjectPath)!, "obj")
            ),
            "Bundle mode must not restore or package registered .sfproj applications."
        );
        Assert.IsFalse(
            Directory.Exists(Path.Combine(workspace.GuestExecutableDirectory, "obj")),
            "Bundle mode must not build or publish referenced service projects."
        );
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    [DoNotParallelize]
    public async Task SecondProjectBuildFailureAfterFirstSucceedsBlocksThirdBuildAndAllClusterOperations()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var interceptLog = Path.Combine(harness.RootDirectory, "cluster-ops.log");
        var modulesRoot = WriteMockServiceFabricModule(
            harness.RootDirectory,
            BuildStrictInterceptorModule(interceptLog)
        );
        var originalPsModulePath = Environment.GetEnvironmentVariable("PSModulePath");

        try
        {
            PrependPsModulePath(modulesRoot, originalPsModulePath);

            var existingWorkspace = CreateThreeAppBrokenSecondWorkspace(
                harness.RootDirectory,
                "seq-existing"
            );
            var existingBuilder = DistributedApplication.CreateBuilder(
                new DistributedApplicationOptions { DisableDashboard = true }
            );
            var existingCluster = existingBuilder
                .AddServiceFabricCluster("fabric", new ServiceFabricNodeType("Worker", 1))
                .UseExistingCluster(new string('a', 64));
            RegisterThreeProjects(existingCluster, existingWorkspace);

            var existingStates = await RunWorkerUntilTerminalClusterAsync(
                existingBuilder,
                "fabric"
            );
            AssertSequentialSecondBuildFailure(existingWorkspace, existingStates, interceptLog);

            var freshWorkspace = CreateThreeAppBrokenSecondWorkspace(
                harness.RootDirectory,
                "seq-fresh"
            );
            var (realWork, _, _) = harness.CreateIsolatedRoots("seq-fresh-guard");
            var junctionWork = harness.CreateDirectoryJunction("seq-fresh-link", realWork);
            var freshBuilder = DistributedApplication.CreateBuilder(
                new DistributedApplicationOptions { DisableDashboard = true }
            );
            var freshCluster = freshBuilder
                .AddServiceFabricCluster("fabric", new ServiceFabricNodeType("Worker", 1))
                .UseDedicatedCluster(
                    junctionWork,
                    @"C:\FLSdetOffline\Data",
                    @"C:\FLSdetOffline\Logs"
                )
                .Overwrite(force: true);
            RegisterThreeProjects(freshCluster, freshWorkspace);

            var freshStates = await RunWorkerUntilTerminalClusterAsync(freshBuilder, "fabric");
            AssertSequentialSecondBuildFailure(freshWorkspace, freshStates, interceptLog);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PSModulePath", originalPsModulePath);
        }
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    [DoNotParallelize]
    public async Task SecondApplicationBadParameterBlocksAllProvisionResetAndRegisterOperations()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var repoRoot = FabricLiftOfflineScriptHarness.GetRepositoryRoot();
        var guestProject = Path.Combine(
            repoRoot,
            "samples",
            "FabricLift.GuestApp",
            "FabricLift.GuestApp.sfproj"
        );
        var secondProject = Path.Combine(
            repoRoot,
            "samples",
            "FabricLift.SecondApp",
            "FabricLift.SecondApp.sfproj"
        );
        var interceptLog = Path.Combine(harness.RootDirectory, "bad-param-ops.log");
        var modulesRoot = WriteMockServiceFabricModule(
            harness.RootDirectory,
            BuildStrictInterceptorModule(interceptLog)
        );
        var originalPsModulePath = Environment.GetEnvironmentVariable("PSModulePath");

        try
        {
            PrependPsModulePath(modulesRoot, originalPsModulePath);

            var existingBuilder = DistributedApplication.CreateBuilder(
                new DistributedApplicationOptions { DisableDashboard = true }
            );
            var existingCluster = existingBuilder
                .AddServiceFabricCluster("fabric", new ServiceFabricNodeType("Worker", 1))
                .UseExistingCluster(new string('b', 64));
            RegisterSecondAppWithUndeclaredParameter(existingCluster, guestProject, secondProject);

            var existingStates = await RunWorkerUntilTerminalClusterAsync(
                existingBuilder,
                "fabric"
            );
            AssertBadSecondParameterFailure(existingStates, interceptLog);

            var (realWork, _, _) = harness.CreateIsolatedRoots("param-fresh-guard");
            var junctionWork = harness.CreateDirectoryJunction("param-fresh-link", realWork);
            var freshBuilder = DistributedApplication.CreateBuilder(
                new DistributedApplicationOptions { DisableDashboard = true }
            );
            var freshCluster = freshBuilder
                .AddServiceFabricCluster("fabric", new ServiceFabricNodeType("Worker", 1))
                .UseDedicatedCluster(
                    junctionWork,
                    @"C:\FLSdetOffline\Data",
                    @"C:\FLSdetOffline\Logs"
                )
                .Overwrite(force: true);
            RegisterSecondAppWithUndeclaredParameter(freshCluster, guestProject, secondProject);

            var freshStates = await RunWorkerUntilTerminalClusterAsync(freshBuilder, "fabric");
            AssertBadSecondParameterFailure(freshStates, interceptLog);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PSModulePath", originalPsModulePath);
        }
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    public async Task PackageLocationWithSpacesSucceedsWhileReparsePathsAndPostValidationTamperingFailClosed()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var workspace = CopyCleanSampleWorkspace(harness.RootDirectory, "spaces-and-safety");
        var spaceOutput = Path.Combine(
            harness.RootDirectory,
            "Owned Space Parent",
            "Package Output"
        );
        Directory.CreateDirectory(Path.GetDirectoryName(spaceOutput)!);

        await InvokePackageAsync(workspace.GuestProjectPath, "Release", spaceOutput);
        Assert.IsTrue(
            File.Exists(Path.Combine(spaceOutput, "GuestService", "Code", "FabricLift.Guest.exe")),
            "Official Package target must stage FabricLift.Guest.exe into PackageLocation containing spaces."
        );

        var validateResult = harness.RunEntryPoint(
            JsonSerializer.Serialize(
                new
                {
                    operation = "validate",
                    endpoint = "127.0.0.1:19000",
                    packagePath = spaceOutput,
                    applicationName = "fabric:/FabricLiftGuest",
                    parameters = new Dictionary<string, string>
                    {
                        ["GuestPlacement"] = "NodeTypeName == Worker",
                    },
                }
            )
        );
        Assert.AreEqual(0, validateResult.ExitCode, validateResult.Stderr);
        using var validateDoc = JsonDocument.Parse(validateResult.Stdout);
        var pinnedHash = validateDoc.RootElement.GetProperty("packageSha256").GetString()!;
        var pinnedTree = validateDoc.RootElement.GetProperty("packageTreeSha256").GetString()!;

        var tamperScript = $$"""
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')
            $pkg = '{{spaceOutput.Replace("'", "''", StringComparison.Ordinal)}}'
            Add-Content -LiteralPath (Join-Path $pkg 'ApplicationManifest.xml') -Value '<!-- drift -->'
            function Resolve-FabricLiftSdkInstall { [pscustomobject]@{ CodePath = $PWD.Path } }
            function Get-FabricLiftDedicatedState { }
            function Open-FabricLiftHostMutex { $null }
            function Close-FabricLiftHostMutex { param($Mutex) }
            function Assert-FabricLiftActiveManifest { 'manifest.xml' }
            function Connect-ServiceFabricCluster { throw 'Must not connect when packageSha256 drifted' }
            function Register-ServiceFabricApplicationType { throw 'Must not register when packageSha256 drifted' }
            $req = [pscustomobject]@{
                operation = 'deploy'
                endpoint = '127.0.0.1:19000'
                manifestSha256 = ('C' * 64)
                nodeTypes = @([pscustomobject]@{ name = 'Worker'; count = 1 })
                applicationName = 'fabric:/FabricLiftGuest'
                packagePath = $pkg
                packageSha256 = '{{pinnedHash}}'
                packageTreeSha256 = '{{pinnedTree}}'
                parameters = [pscustomobject]@{ GuestPlacement = 'NodeTypeName == Worker' }
            }
            try {
                [void](Invoke-FabricLiftDeploy $req)
                throw 'Expected drifted package rejection'
            } catch [InvalidOperationException] {
                [Console]::Out.Write($_.Exception.Message)
            }
            """;
        var tamperResult = harness.RunIsolatedScript(tamperScript, mockDedicatedHost: true);
        Assert.AreEqual(0, tamperResult.ExitCode, tamperResult.Stderr);
        Assert.AreEqual("Package changed after offline validation.", tamperResult.Stdout);

        var unbuiltWorkspace = CopyCleanSampleWorkspace(harness.RootDirectory, "reparse-src");
        var junctionAppDir = harness.CreateDirectoryJunction(
            "reparse-app-link",
            Path.GetDirectoryName(unbuiltWorkspace.GuestProjectPath)!
        );
        var reparseProject = Path.Combine(junctionAppDir, "FabricLift.GuestApp.sfproj");

        var reparseBuilder = DistributedApplication.CreateBuilder(
            new DistributedApplicationOptions { DisableDashboard = true }
        );
        reparseBuilder
            .AddServiceFabricCluster("fabric", new ServiceFabricNodeType("Worker", 1))
            .UseExistingCluster(new string('d', 64))
            .AddServiceFabricProject("guest", "fabric:/FabricLiftGuest", reparseProject);

        var reparseStates = await RunWorkerUntilTerminalClusterAsync(reparseBuilder, "fabric");
        Assert.AreEqual(
            KnownResourceStates.FailedToStart,
            reparseStates.Cluster.Snapshot.State?.Text
        );
        StringAssert.Contains(
            GetPropertyText(reparseStates.Cluster.Snapshot, "Reason"),
            "reparse points"
        );
        Assert.IsFalse(
            Directory.Exists(
                Path.Combine(Path.GetDirectoryName(unbuiltWorkspace.GuestProjectPath)!, "obj")
            ),
            "Reparse project path must be rejected before MSBuild executes."
        );
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    public void PreparedPrebuiltDirectoryIgnoresSourceMutationAfterValidation()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var source = CreateParameterPackage(harness, "1");

        AssertDeploymentUsesSnapshot(
            harness,
            source,
            Path.Combine(source, "ApplicationManifest.xml")
        );
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    public void PreparedPrebuiltArchiveIgnoresSourceMutationAfterValidation()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var directory = CreateParameterPackage(harness, "1");
        var source = Path.Combine(harness.RootDirectory, "input.sfpkg");
        ZipFile.CreateFromDirectory(directory, source);

        AssertDeploymentUsesSnapshot(harness, source, source);
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    public void OfflineNativeValidationRejectsInvalidEffectiveDefault()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var source = CreateParameterPackage(harness, "not-an-integer");

        var result = ValidatePackage(harness, source);

        Assert.AreEqual(1, result.ExitCode, result.Stdout);
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    public void OfflineNativeValidationAcceptsOverrideOfInvalidDefault()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var source = CreateParameterPackage(harness, "not-an-integer");

        var result = ValidatePackage(
            harness,
            source,
            new Dictionary<string, string> { ["Instances"] = "2" }
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var receipt = JsonDocument.Parse(result.Stdout);
        Assert.AreEqual(
            "ParameterType",
            receipt.RootElement.GetProperty("packageTypeName").GetString()
        );
        Assert.AreEqual(
            JsonValueKind.Null,
            receipt.RootElement.GetProperty("packagePath").ValueKind
        );
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    public void OfflineSnapshotRejectsNestedPackageJunction()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var source = CreateParameterPackage(harness, "1");
        harness.CreateDirectoryJunction(
            Path.Combine("parameters", "link"),
            Path.Combine(harness.RootDirectory, "outside-package")
        );

        var result = ValidatePackage(harness, source, snapshotPackage: true);

        Assert.AreEqual(1, result.ExitCode, result.Stdout);
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    public async Task MixedFreshPreflightRejectsInvalidPrebuiltDefaultBeforeFresh()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var workspace = CopyCleanSampleWorkspace(harness.RootDirectory, "mixed-clean");
        var package = CreateParameterPackage(harness, "not-an-integer");
        var (realWork, _, _) = harness.CreateIsolatedRoots("mixed-fresh-guard");
        var workLink = harness.CreateDirectoryJunction("mixed-work-link", realWork);
        var builder = DistributedApplication.CreateBuilder(
            new DistributedApplicationOptions { DisableDashboard = true }
        );
        var cluster = builder
            .AddServiceFabricCluster("fabric", new ServiceFabricNodeType("Worker", 1))
            .UseDedicatedCluster(workLink, @"C:\FLSdetOffline\Data", @"C:\FLSdetOffline\Logs");
        cluster.AddServiceFabricProject(
            "guest",
            "fabric:/FabricLiftGuest",
            workspace.GuestProjectPath,
            new Dictionary<string, string> { ["GuestPlacement"] = "NodeTypeName == Worker" }
        );
        cluster.AddServiceFabricApplication("prebuilt", "fabric:/ParameterGuest", package);

        var states = await RunWorkerUntilTerminalClusterAsync(builder, "fabric");

        Assert.AreEqual(KnownResourceStates.FailedToStart, states.Cluster.Snapshot.State?.Text);
        Assert.AreEqual(
            "Package preparation for 'prebuilt' failed. Offline validation failed. Check package contents, declared parameters and the pinned SDK. Cluster was not changed.",
            GetPropertyText(states.Cluster.Snapshot, "Reason")
        );
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    public async Task PrepareAsyncRejectsCollidingApplicationTypeNamesAcrossDistinctPackagesBeforeClusterOperations()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var workspace = CopyCleanSampleWorkspace(harness.RootDirectory, "collision-check");
        var collidingManifestPath = Path.Combine(
            Path.GetDirectoryName(workspace.SecondProjectPath)!,
            "ApplicationPackageRoot",
            "ApplicationManifest.xml"
        );
        var collidingManifest = File.ReadAllText(collidingManifestPath, Utf8NoBom)
            .Replace("FabricLiftSecondType", "FabricLiftGuestType", StringComparison.Ordinal)
            .Replace(
                "NodeTypeName == Worker",
                "NodeTypeName == StatelessWorker",
                StringComparison.Ordinal
            );
        File.WriteAllText(collidingManifestPath, collidingManifest, Utf8NoBom);

        var (realWork, _, _) = harness.CreateIsolatedRoots("collision-fresh-guard");
        var junctionWork = harness.CreateDirectoryJunction("collision-fresh-link", realWork);
        var builder = DistributedApplication.CreateBuilder(
            new DistributedApplicationOptions { DisableDashboard = true }
        );
        var cluster = builder
            .AddServiceFabricCluster("fabric", new ServiceFabricNodeType("Worker", 1))
            .UseDedicatedCluster(junctionWork, @"C:\FLSdetOffline\Data", @"C:\FLSdetOffline\Logs")
            .Overwrite(force: true);
        cluster.AddServiceFabricProject(
            "guest",
            "fabric:/FabricLiftGuest",
            workspace.GuestProjectPath
        );
        cluster.AddServiceFabricProject(
            "second",
            "fabric:/FabricLiftSecond",
            workspace.SecondProjectPath
        );

        var states = await RunWorkerUntilTerminalClusterAsync(builder, "fabric");

        Assert.AreEqual(KnownResourceStates.FailedToStart, states.Cluster.Snapshot.State?.Text);
        var reason = GetPropertyText(states.Cluster.Snapshot, "Reason");
        StringAssert.StartsWith(
            reason,
            "Package preparation for 'second'",
            StringComparison.Ordinal
        );
        StringAssert.Contains(reason, "Use a distinct application type name for each application.");
        StringAssert.EndsWith(reason, "Cluster was not changed.", StringComparison.Ordinal);
    }

    [TestMethod]
    [TestCategory("Portable")]
    [DataRow("inputs", false, DisplayName = "FreshPrebuiltDirectoryUnderWork")]
    [DataRow("inputs", true, DisplayName = "FreshPrebuiltArchiveUnderWork")]
    [DataRow("FabricLiftBundles-backup", false, DisplayName = "FreshPrebuiltWorkSiblingPrefix")]
    public async Task FreshPrebuiltOnlyLeavesOrdinaryWorkInputsForDeployment(
        string folder,
        bool archive
    )
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var cluster = CreateFreshPreparationFixture(harness, out var work, out _, out _);
        var input = Path.Combine(work, folder);
        Directory.CreateDirectory(input);
        var manifest = Path.Combine(input, "ApplicationManifest.xml");
        File.WriteAllText(manifest, "<ApplicationManifest />");
        var package = archive ? CreateArchive(input) : input;
        cluster.AddServiceFabricApplication("guest", "fabric:/Guest", package);

        var prepared = await InvokePreparationAsync(cluster.Resource).ConfigureAwait(false);

        Assert.AreEqual(0, prepared.Count, "Prebuilt-only validation must remain at deployment.");
    }

    [TestMethod]
    [TestCategory("Portable")]
    [DataRow("Work", "", DisplayName = "PrebuiltWorkRootItself")]
    [DataRow("Work", "fabricliftgenerations/input", DisplayName = "PrebuiltGenerationState")]
    [DataRow("Work", "FabricLiftBundles/input", DisplayName = "PrebuiltBundleState")]
    [DataRow("Work", "FabricLiftPackages/input.sfpkg", DisplayName = "PrebuiltPackageState")]
    [DataRow("Work", "FabricLiftDeployments/input.sfpkg", DisplayName = "PrebuiltDeploymentState")]
    [DataRow("Data", "input", DisplayName = "PrebuiltDataRoot")]
    [DataRow("Logs", "input", DisplayName = "PrebuiltLogRoot")]
    [DataRow("", "", DisplayName = "PrebuiltAncestorOfDedicatedRoots")]
    public async Task FreshPrebuiltOnlyRejectsOverlappingOwnedState(string root, string input)
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var cluster = CreateFreshPreparationFixture(
            harness,
            out var work,
            out var data,
            out var log
        );
        var package = Path.Combine(
            root switch
            {
                "Work" => work,
                "Data" => data,
                "Logs" => log,
                _ => harness.RootDirectory,
            },
            input
        );
        cluster.AddServiceFabricApplication("guest", "fabric:/Guest", package);

        var failure = await GetPreparationFailureAsync(cluster.Resource).ConfigureAwait(false);

        Assert.AreEqual(
            "Package preparation for 'guest' failed. Keep prebuilt package inputs separate from dedicated data, log and generated work state. Cluster was not changed.",
            failure.Message
        );
    }

    [TestMethod]
    [TestCategory("Portable")]
    public async Task FreshProjectStillRejectsOrdinaryWorkInputBeforePackaging()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var cluster = CreateFreshPreparationFixture(harness, out var work, out _, out _);
        cluster.AddServiceFabricProject(
            "guest",
            "fabric:/Guest",
            Path.Combine(work, "Guest.sfproj")
        );

        var failure = await GetPreparationFailureAsync(cluster.Resource).ConfigureAwait(false);

        Assert.AreEqual(
            "Package preparation for 'guest' (Guest.sfproj, configuration 'Release') failed. Keep project inputs outside dedicated work, data and log roots. Cluster was not changed.",
            failure.Message
        );
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void OwnedWorkspaceCleanupUnlinksJunctionAndDeletesSiblingPackage()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var staging = Path.Combine(harness.RootDirectory, "staging");
        var package = Path.Combine(staging, "package", "Code");
        Directory.CreateDirectory(package);
        File.WriteAllText(Path.Combine(package, "entry.txt"), "staged");
        var outside = Path.Combine(harness.RootDirectory, "outside");
        harness.CreateDirectoryJunction(Path.Combine("staging", "link"), outside);
        var sentinel = Path.Combine(outside, "entry.txt");
        File.WriteAllText(sentinel, "keep");

        var cleaned = InvokeOwnedWorkspaceCleanup(staging);

        Assert.IsTrue(cleaned);
        Assert.IsFalse(Path.Exists(staging));
        Assert.AreEqual("keep", File.ReadAllText(sentinel));
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void OwnedWorkspaceCleanupRefusesJunctionAsRoot()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var outside = Path.Combine(harness.RootDirectory, "outside");
        var staging = harness.CreateDirectoryJunction("staging", outside);
        var sentinel = Path.Combine(outside, "entry.txt");
        File.WriteAllText(sentinel, "keep");

        var failure = Assert.ThrowsExactly<TargetInvocationException>(() =>
            InvokeOwnedWorkspaceCleanup(staging)
        );

        Assert.IsInstanceOfType<IOException>(failure.InnerException);
        Assert.IsTrue(Path.Exists(staging));
        Assert.AreEqual("keep", File.ReadAllText(sentinel));
    }

    [TestMethod]
    [TestCategory("Portable")]
    [DataRow(
        "data",
        "",
        DisplayName = "WhenFreshMixedPrebuiltContainsDataBaseThenRejectedBeforeProjectPackaging"
    )]
    [DataRow(
        "log",
        "\\",
        DisplayName = "WhenFreshMixedPrebuiltContainsLogBaseWithTrailingSlashThenRejectedBeforeProjectPackaging"
    )]
    public async Task FreshMixedRegistrationRejectsPrebuiltContainingDataOrLogBaseBeforeProjectPackaging(
        string selectedParent,
        string trailingSuffix
    )
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var work = Path.Combine(harness.RootDirectory, "Work");
        var driveRoot = Path.GetPathRoot(work)!;
        var dataParent = Path.Combine(driveRoot, $"fl-{Guid.NewGuid():N}");
        var logParent = Path.Combine(driveRoot, $"fl-{Guid.NewGuid():N}");
        var parents = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["data"] = dataParent,
            ["log"] = logParent,
        };
        var missingProject = Path.Combine(harness.RootDirectory, "App", "First.sfproj");
        var builder = DistributedApplication.CreateBuilder(
            new DistributedApplicationOptions { DisableDashboard = true }
        );
        var cluster = builder
            .AddServiceFabricCluster("fabric", new ServiceFabricNodeType("Worker", 1))
            .UseDedicatedCluster(
                work,
                Path.Combine(dataParent, "Data"),
                Path.Combine(logParent, "Logs")
            );
        cluster.AddServiceFabricProject("first", "fabric:/First", missingProject);
        cluster.AddServiceFabricApplication(
            "second",
            "fabric:/Second",
            parents[selectedParent] + trailingSuffix
        );

        var states = await RunWorkerUntilTerminalClusterAsync(builder, "fabric")
            .ConfigureAwait(false);

        Assert.AreEqual(KnownResourceStates.FailedToStart, states.Cluster.Snapshot.State?.Text);
        Assert.AreEqual(
            "Package preparation for 'second' failed. Keep prebuilt package inputs separate from dedicated data, log and generated work state. Cluster was not changed.",
            GetPropertyText(states.Cluster.Snapshot, "Reason")
        );
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void OwnedWorkspaceCleanupWithLockedEntryReturnsFalseDeletesSiblingAndPreservesNestedJunctionTarget()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var staging = Path.Combine(harness.RootDirectory, "staging");
        var lockedDir = Path.Combine(staging, "package-locked");
        Directory.CreateDirectory(lockedDir);
        var lockedFile = Path.Combine(lockedDir, "locked.txt");
        var siblingDir = Path.Combine(staging, "package-sibling");
        var siblingCode = Path.Combine(siblingDir, "Code");
        Directory.CreateDirectory(siblingCode);
        File.WriteAllText(Path.Combine(siblingCode, "entry.txt"), "staged");
        Directory.CreateDirectory(Path.Combine(siblingDir, "nested"));
        var outside = Path.Combine(harness.RootDirectory, "outside");
        harness.CreateDirectoryJunction(
            Path.Combine("staging", "package-sibling", "nested", "link"),
            outside
        );
        var sentinel = Path.Combine(outside, "entry.txt");
        File.WriteAllText(sentinel, "keep");

        bool cleaned;
        using (
            var stream = new FileStream(
                lockedFile,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.None
            )
        )
        {
            cleaned = InvokeOwnedWorkspaceCleanup(staging);
        }

        Assert.IsFalse(cleaned);
        Assert.IsFalse(Path.Exists(siblingDir));
        Assert.IsTrue(File.Exists(lockedFile));
        Assert.AreEqual("keep", File.ReadAllText(sentinel));
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    public async Task DedicatedModeRejectsApplicationProjectInsideDedicatedClusterRootsBeforePackaging()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var dedicatedWork = Path.Combine(harness.RootDirectory, "dedicated-work");
        var workspace = CopyCleanSampleWorkspace(dedicatedWork, "inside-work-root");

        var builder = DistributedApplication.CreateBuilder(
            new DistributedApplicationOptions { DisableDashboard = true }
        );
        var cluster = builder
            .AddServiceFabricCluster("fabric", new ServiceFabricNodeType("Worker", 1))
            .UseDedicatedCluster(dedicatedWork, @"C:\FLSdetOffline\Data", @"C:\FLSdetOffline\Logs")
            .Overwrite(force: true);
        cluster.AddServiceFabricProject(
            "guest",
            "fabric:/FabricLiftGuest",
            workspace.GuestProjectPath
        );

        var states = await RunWorkerUntilTerminalClusterAsync(builder, "fabric");

        Assert.AreEqual(KnownResourceStates.FailedToStart, states.Cluster.Snapshot.State?.Text);
        var reason = GetPropertyText(states.Cluster.Snapshot, "Reason");
        StringAssert.StartsWith(
            reason,
            "Package preparation for 'guest'",
            StringComparison.Ordinal
        );
        StringAssert.EndsWith(reason, "Cluster was not changed.", StringComparison.Ordinal);
        Assert.IsFalse(
            Directory.Exists(
                Path.Combine(Path.GetDirectoryName(workspace.GuestProjectPath)!, "obj")
            ),
            "Application project inside dedicated WorkRoot must be rejected before MSBuild writes into dedicated roots."
        );
    }

    private static IResourceBuilder<ServiceFabricClusterResource> CreateFreshPreparationFixture(
        FabricLiftOfflineScriptHarness harness,
        out string work,
        out string data,
        out string log
    )
    {
        work = Path.Combine(harness.RootDirectory, "Work");
        // Registration limits the data/log base length. These paths are never created or used.
        var shortParent = Path.Combine(Path.GetPathRoot(work)!, $"fl-{Guid.NewGuid():N}");
        data = Path.Combine(shortParent, "Data");
        log = Path.Combine(shortParent, "Logs");
        var builder = DistributedApplication.CreateBuilder(
            new DistributedApplicationOptions { DisableDashboard = true }
        );
        return builder.AddServiceFabricCluster("fabric").UseDedicatedCluster(work, data, log);
    }

    private static string CreateArchive(string input)
    {
        var archive = input + ".sfpkg";
        ZipFile.CreateFromDirectory(input, archive);
        return archive;
    }

    private static async Task<IDictionary> InvokePreparationAsync(
        ServiceFabricClusterResource cluster
    )
    {
        var method = typeof(ServiceFabricClusterResource)
            .Assembly.GetType(
                "ServiceFabric.Aspire.Hosting.FabricLiftPreparation",
                throwOnError: true
            )!
            .GetMethod("PrepareAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        // A null process makes package builds and native invocations impossible in this fixture.
        var task = (Task)method.Invoke(null, [cluster, null, CancellationToken.None])!;
        await task.ConfigureAwait(false);
        return (IDictionary)task.GetType().GetProperty("Result")!.GetValue(task)!;
    }

    private static async Task<Exception> GetPreparationFailureAsync(
        ServiceFabricClusterResource cluster
    )
    {
        var failure = await Assert
            .ThrowsAsync<Exception>(() => InvokePreparationAsync(cluster))
            .ConfigureAwait(false);
        Assert.AreEqual(
            "ServiceFabric.Aspire.Hosting.FabricLiftPreparationFailure",
            failure.GetType().FullName
        );
        return failure;
    }

    private static bool InvokeOwnedWorkspaceCleanup(string staging)
    {
        var method = typeof(ServiceFabricClusterResource)
            .Assembly.GetType("ServiceFabric.Aspire.Hosting.FabricLiftProcess", throwOnError: true)!
            .GetMethod("TryDeleteOwnedDirectory", BindingFlags.NonPublic | BindingFlags.Static)!;
        return (bool)method.Invoke(null, [staging])!;
    }

    private static string CreateParameterPackage(
        FabricLiftOfflineScriptHarness harness,
        string defaultInstances
    )
    {
        var source = harness.CreateDirectoryPackage(
            "parameters",
            $$"""
            <ApplicationManifest ApplicationTypeName="ParameterType" ApplicationTypeVersion="1.0.0"
                                 xmlns="http://schemas.microsoft.com/2011/01/fabric">
              <Parameters>
                <Parameter Name="Instances" DefaultValue="{{defaultInstances}}" />
                <Parameter Name="Placement" DefaultValue="NodeTypeName == Worker" />
              </Parameters>
              <ServiceManifestImport>
                <ServiceManifestRef ServiceManifestName="ParameterService" ServiceManifestVersion="1.0.0" />
              </ServiceManifestImport>
              <DefaultServices>
                <Service Name="Guest">
                  <StatelessService ServiceTypeName="ParameterServiceType" InstanceCount="[Instances]">
                    <SingletonPartition />
                    <PlacementConstraints>[Placement]</PlacementConstraints>
                  </StatelessService>
                </Service>
              </DefaultServices>
            </ApplicationManifest>
            """
        );
        var service = Path.Combine(source, "ParameterService");
        Directory.CreateDirectory(Path.Combine(service, "Code"));
        File.WriteAllText(Path.Combine(service, "Code", "entry.cmd"), "@exit /b 0\r\n", Utf8NoBom);
        File.WriteAllText(
            Path.Combine(service, "ServiceManifest.xml"),
            """
            <ServiceManifest Name="ParameterService" Version="1.0.0"
                             xmlns="http://schemas.microsoft.com/2011/01/fabric">
              <ServiceTypes>
                <StatelessServiceType ServiceTypeName="ParameterServiceType" UseImplicitHost="true" />
              </ServiceTypes>
              <CodePackage Name="Code" Version="1.0.0">
                <EntryPoint><ExeHost><Program>entry.cmd</Program></ExeHost></EntryPoint>
              </CodePackage>
            </ServiceManifest>
            """,
            Utf8NoBom
        );
        return source;
    }

    private static FabricLiftScriptResult ValidatePackage(
        FabricLiftOfflineScriptHarness harness,
        string source,
        IReadOnlyDictionary<string, string>? parameters = null,
        bool snapshotPackage = false
    ) =>
        harness.RunEntryPoint(
            JsonSerializer.Serialize(
                new
                {
                    operation = "validate",
                    applicationName = "fabric:/Guest",
                    packagePath = source,
                    parameters,
                    snapshotPackage,
                }
            )
        );

    private static void AssertDeploymentUsesSnapshot(
        FabricLiftOfflineScriptHarness harness,
        string source,
        string inputToMutate
    )
    {
        var validation = ValidatePackage(harness, source, snapshotPackage: true);
        Assert.AreEqual(0, validation.ExitCode, validation.Stderr);
        using var receipt = JsonDocument.Parse(validation.Stdout);
        var package = receipt.RootElement.GetProperty("packagePath").GetString();
        var hash = receipt.RootElement.GetProperty("packageSha256").GetString();
        var treeHash = receipt.RootElement.GetProperty("packageTreeSha256").GetString();
        Assert.IsNotNull(package);
        StringAssert.StartsWith(package, harness.ScriptDirectory + Path.DirectorySeparatorChar);
        File.WriteAllText(inputToMutate, "changed after offline validation", Utf8NoBom);

        var deploy = harness.RunIsolatedScript(
            $$"""
            $ErrorActionPreference = 'Stop'
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')
            function Resolve-FabricLiftSdkInstall { [pscustomobject]@{ CodePath = $PWD.Path } }
            function Get-FabricLiftDedicatedState { }
            function Open-FabricLiftHostMutex { $null }
            function Close-FabricLiftHostMutex { param($Mutex) }
            function Assert-FabricLiftActiveManifest { 'manifest.xml' }
            function Connect-FabricLiftCluster { }
            function Test-ServiceFabricApplicationPackage {
                param($ApplicationPackagePath, $ApplicationParameter)
                if ((Get-FabricLiftApplicationManifestIdentity $ApplicationPackagePath).TypeName -cne 'ParameterType' -or
                    $ApplicationParameter.Count -ne 2 -or $ApplicationParameter.Instances -cne '2' -or
                    $ApplicationParameter.Placement -cne 'NodeTypeName == Worker') {
                    throw 'Deployment did not validate snapshot identity and effective parameters.'
                }
                $true
            }
            function Get-FabricLiftProvisionedManifestHash { 'manifest-hash' }
            function Wait-FabricLiftObservationReady { throw 'offline-deployment-validated' }
            $request = [pscustomobject]@{
                operation = 'deploy'
                endpoint = '127.0.0.1:19000'
                manifestSha256 = ('C' * 64)
                nodeTypes = @([pscustomobject]@{ name = 'Worker'; count = 1 })
                applicationName = 'fabric:/Guest'
                packagePath = '{{package.Replace("'", "''", StringComparison.Ordinal)}}'
                packageSha256 = '{{hash}}'
                packageTreeSha256 = '{{treeHash}}'
                parameters = [pscustomobject]@{ Instances = '2' }
            }
            try {
                [void](Invoke-FabricLiftDeploy $request)
                throw 'Expected offline stop.'
            } catch {
                if ($_.Exception.Message -cne 'offline-deployment-validated') { throw }
                [Console]::Out.Write('validated')
            }
            """,
            mockDedicatedHost: true
        );

        Assert.AreEqual(0, deploy.ExitCode, deploy.Stderr);
        Assert.AreEqual("validated", deploy.Stdout);
    }

    private static void RegisterThreeProjects(
        IResourceBuilder<ServiceFabricClusterResource> cluster,
        ThreeAppWorkspace workspace
    )
    {
        cluster.AddServiceFabricProject(
            "first",
            "fabric:/FabricLiftFirst",
            workspace.FirstProjectPath,
            new Dictionary<string, string> { ["GuestPlacement"] = "NodeTypeName == Worker" }
        );
        cluster.AddServiceFabricProject(
            "second",
            "fabric:/FabricLiftSecond",
            workspace.BrokenSecondProjectPath,
            new Dictionary<string, string> { ["GuestPlacement"] = "NodeTypeName == Worker" }
        );
        cluster.AddServiceFabricProject(
            "third",
            "fabric:/FabricLiftThird",
            workspace.ThirdProjectPath,
            new Dictionary<string, string> { ["GuestPlacement"] = "NodeTypeName == Worker" }
        );
    }

    private static void AssertSequentialSecondBuildFailure(
        ThreeAppWorkspace workspace,
        (ResourceEvent Cluster, IReadOnlyDictionary<string, ResourceEvent> Resources) states,
        string interceptLog
    )
    {
        Assert.IsTrue(
            Directory.Exists(
                Path.Combine(Path.GetDirectoryName(workspace.FirstProjectPath)!, "obj")
            ),
            "First .sfproj must have executed packaging before second .sfproj failed."
        );
        Assert.IsFalse(
            Directory.Exists(
                Path.Combine(Path.GetDirectoryName(workspace.ThirdProjectPath)!, "obj")
            ),
            "Third .sfproj must not execute packaging after second .sfproj fails."
        );
        Assert.IsFalse(
            File.Exists(interceptLog),
            "No Service Fabric cluster/provision/reset/register cmdlets may run after a preparation failure."
        );

        var reason = GetPropertyText(states.Cluster.Snapshot, "Reason");
        StringAssert.StartsWith(
            reason,
            "Package preparation for 'second' (BrokenSecondApp.sfproj, configuration 'Release') failed. Service Fabric Package failed in dotnet msbuild",
            StringComparison.Ordinal
        );
        StringAssert.EndsWith(reason, "Cluster was not changed.", StringComparison.Ordinal);

        foreach (
            var resourceName in new[]
            {
                "fabric",
                "fabric-node-1 | Worker",
                "first",
                "second",
                "third",
            }
        )
        {
            Assert.IsTrue(
                states.Resources.TryGetValue(resourceName, out var resourceEvent),
                $"Missing failure state for resource '{resourceName}'."
            );
            Assert.AreEqual(KnownResourceStates.FailedToStart, resourceEvent.Snapshot.State?.Text);
            Assert.AreEqual(reason, GetPropertyText(resourceEvent.Snapshot, "Reason"));
        }
    }

    private static void RegisterSecondAppWithUndeclaredParameter(
        IResourceBuilder<ServiceFabricClusterResource> cluster,
        string guestProject,
        string secondProject
    )
    {
        cluster.AddServiceFabricProject(
            "first",
            "fabric:/FabricLiftGuest",
            guestProject,
            new Dictionary<string, string> { ["GuestPlacement"] = "NodeTypeName == Worker" }
        );
        cluster.AddServiceFabricProject(
            "second",
            "fabric:/FabricLiftSecond",
            secondProject,
            new Dictionary<string, string> { ["UndeclaredParam"] = "NodeTypeName == Worker" }
        );
    }

    private static void AssertBadSecondParameterFailure(
        (ResourceEvent Cluster, IReadOnlyDictionary<string, ResourceEvent> Resources) states,
        string interceptLog
    )
    {
        Assert.IsFalse(
            File.Exists(interceptLog),
            "No Service Fabric cluster/provision/reset/register cmdlets may run when second app parameter validation fails."
        );

        const string expectedReason =
            "Package preparation for 'second' (FabricLift.SecondApp.sfproj, configuration 'Release') failed. Offline validation failed. Check package contents, declared parameters and the pinned SDK. Cluster was not changed.";
        var actualReason = GetPropertyText(states.Cluster.Snapshot, "Reason");
        Assert.AreEqual(expectedReason, actualReason);

        foreach (
            var resourceName in new[] { "fabric", "fabric-node-1 | Worker", "first", "second" }
        )
        {
            Assert.IsTrue(states.Resources.TryGetValue(resourceName, out var resourceEvent));
            Assert.AreEqual(KnownResourceStates.FailedToStart, resourceEvent.Snapshot.State?.Text);
            Assert.AreEqual(expectedReason, GetPropertyText(resourceEvent.Snapshot, "Reason"));
        }
    }

    private static async Task InvokePackageAsync(
        string projectPath,
        string configuration,
        string output
    )
    {
        var projectType = typeof(ServiceFabricClusterResource).Assembly.GetType(
            "ServiceFabric.Aspire.Hosting.FabricLiftProject",
            throwOnError: true
        )!;
        var packageMethod = projectType.GetMethod(
            "PackageAsync",
            BindingFlags.NonPublic | BindingFlags.Static
        )!;
        var task = (Task)
            packageMethod.Invoke(
                null,
                [projectPath, configuration, output, CancellationToken.None]
            )!;
        await task.ConfigureAwait(false);
    }

    private static async Task<(
        ResourceEvent Cluster,
        IReadOnlyDictionary<string, ResourceEvent> Resources
    )> RunWorkerUntilTerminalClusterAsync(
        IDistributedApplicationBuilder builder,
        string clusterName
    )
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await using var provider = builder.Services.BuildServiceProvider();
        var notifications = provider.GetRequiredService<ResourceNotificationService>();
        var model =
            provider.GetService<DistributedApplicationModel>()
            ?? new DistributedApplicationModel(builder.Resources);
        var cluster = model.Resources.OfType<ServiceFabricClusterResource>().Single();
        // These Fresh fixtures exercise offline preparation, independent of the operator's token.
        using var dedicatedWorker =
            cluster.Mode == ServiceFabricClusterMode.Fresh
                ? FabricLiftWorkerFixture.Create(cluster, notifications, static () => true)
                : null;
        var worker = (IHostedService?)dedicatedWorker ?? CreateWorker(builder, provider);

        await builder
            .Eventing.PublishAsync(new AfterResourcesCreatedEvent(provider, model), cts.Token)
            .ConfigureAwait(false);
        await worker.StartAsync(cts.Token).ConfigureAwait(false);
        try
        {
            await notifications
                .WaitForResourceAsync(
                    clusterName,
                    [KnownResourceStates.Finished, KnownResourceStates.FailedToStart],
                    cts.Token
                )
                .ConfigureAwait(false);
            var snapshotByName = new Dictionary<string, ResourceEvent>(StringComparer.Ordinal);
            foreach (var resource in model.Resources)
            {
                if (notifications.TryGetCurrentState(resource.Name, out var evt))
                {
                    snapshotByName[resource.Name] = evt;
                }
            }

            return (snapshotByName[clusterName], snapshotByName);
        }
        finally
        {
            await worker.StopAsync(cts.Token).ConfigureAwait(false);
        }
    }

    private static IHostedService CreateWorker(
        IDistributedApplicationBuilder builder,
        IServiceProvider provider
    )
    {
        var descriptor = builder.Services.Single(service =>
            service.ServiceType == typeof(IHostedService)
            && service.ImplementationFactory?.Method.DeclaringType?.Assembly
                == typeof(ServiceFabricClusterResource).Assembly
        );
        return (IHostedService)descriptor.ImplementationFactory!(provider);
    }

    private static string GetPropertyText(CustomResourceSnapshot snapshot, string name) =>
        snapshot
            .Properties.FirstOrDefault(property =>
                string.Equals(property.Name, name, StringComparison.Ordinal)
            )
            ?.Value?.ToString()
        ?? string.Empty;

    private static SampleWorkspace CopyCleanSampleWorkspace(string parentRoot, string name)
    {
        var repoRoot = FabricLiftOfflineScriptHarness.GetRepositoryRoot();
        var targetRoot = Path.Combine(parentRoot, name);
        Directory.CreateDirectory(targetRoot);

        foreach (
            var rootFile in new[]
            {
                "Directory.Build.props",
                "Directory.Packages.props",
                "global.json",
            }
        )
        {
            File.Copy(
                Path.Combine(repoRoot, rootFile),
                Path.Combine(targetRoot, rootFile),
                overwrite: true
            );
        }

        var guestDir = Path.Combine(targetRoot, "samples", "FabricLift.Guest");
        Directory.CreateDirectory(Path.Combine(guestDir, "PackageRoot"));
        File.Copy(
            Path.Combine(repoRoot, "samples", "FabricLift.Guest", "FabricLift.Guest.csproj"),
            Path.Combine(guestDir, "FabricLift.Guest.csproj")
        );
        File.Copy(
            Path.Combine(repoRoot, "samples", "FabricLift.Guest", "Program.cs"),
            Path.Combine(guestDir, "Program.cs")
        );
        File.Copy(
            Path.Combine(
                repoRoot,
                "samples",
                "FabricLift.Guest",
                "PackageRoot",
                "ServiceManifest.xml"
            ),
            Path.Combine(guestDir, "PackageRoot", "ServiceManifest.xml")
        );

        var guestAppPath = CopySfprojFolder(repoRoot, targetRoot, "FabricLift.GuestApp");
        var secondAppPath = CopySfprojFolder(repoRoot, targetRoot, "FabricLift.SecondApp");
        return new SampleWorkspace(targetRoot, guestDir, guestAppPath, secondAppPath);
    }

    private static ThreeAppWorkspace CreateThreeAppBrokenSecondWorkspace(
        string parentRoot,
        string name
    )
    {
        var baseWorkspace = CopyCleanSampleWorkspace(parentRoot, name);
        var samplesDir = Path.Combine(baseWorkspace.RootDirectory, "samples");

        var brokenGuestDir = Path.Combine(samplesDir, "FabricLift.BrokenGuest");
        Directory.CreateDirectory(Path.Combine(brokenGuestDir, "PackageRoot"));
        File.Copy(
            Path.Combine(baseWorkspace.GuestExecutableDirectory, "FabricLift.Guest.csproj"),
            Path.Combine(brokenGuestDir, "BrokenGuest.csproj")
        );
        File.Copy(
            Path.Combine(
                baseWorkspace.GuestExecutableDirectory,
                "PackageRoot",
                "ServiceManifest.xml"
            ),
            Path.Combine(brokenGuestDir, "PackageRoot", "ServiceManifest.xml")
        );
        File.WriteAllText(
            Path.Combine(brokenGuestDir, "Program.cs"),
            "BrokenCompilationIdentifierWithoutDeclaration;\r\n",
            Utf8NoBom
        );

        var brokenAppDir = Path.Combine(samplesDir, "FabricLift.BrokenSecondApp");
        Directory.CreateDirectory(Path.Combine(brokenAppDir, "ApplicationPackageRoot"));
        var brokenSfproj = File.ReadAllText(baseWorkspace.GuestProjectPath, Utf8NoBom)
            .Replace(
                "../FabricLift.Guest/FabricLift.Guest.csproj",
                "../FabricLift.BrokenGuest/BrokenGuest.csproj",
                StringComparison.Ordinal
            );
        var brokenSfprojPath = Path.Combine(brokenAppDir, "BrokenSecondApp.sfproj");
        File.WriteAllText(brokenSfprojPath, brokenSfproj, Utf8NoBom);

        var brokenManifest = File.ReadAllText(
                Path.Combine(
                    Path.GetDirectoryName(baseWorkspace.GuestProjectPath)!,
                    "ApplicationPackageRoot",
                    "ApplicationManifest.xml"
                ),
                Utf8NoBom
            )
            .Replace("FabricLiftGuestType", "FabricLiftBrokenType", StringComparison.Ordinal);
        File.WriteAllText(
            Path.Combine(brokenAppDir, "ApplicationPackageRoot", "ApplicationManifest.xml"),
            brokenManifest,
            Utf8NoBom
        );

        return new ThreeAppWorkspace(
            baseWorkspace.GuestProjectPath,
            brokenSfprojPath,
            baseWorkspace.SecondProjectPath
        );
    }

    private static string CopySfprojFolder(string repoRoot, string targetRoot, string folderName)
    {
        var sourceDir = Path.Combine(repoRoot, "samples", folderName);
        var targetDir = Path.Combine(targetRoot, "samples", folderName);
        Directory.CreateDirectory(Path.Combine(targetDir, "ApplicationPackageRoot"));
        var sfprojName = $"{folderName}.sfproj";
        var targetSfproj = Path.Combine(targetDir, sfprojName);
        File.Copy(Path.Combine(sourceDir, sfprojName), targetSfproj);
        File.Copy(
            Path.Combine(sourceDir, "ApplicationPackageRoot", "ApplicationManifest.xml"),
            Path.Combine(targetDir, "ApplicationPackageRoot", "ApplicationManifest.xml")
        );
        return targetSfproj;
    }

    private static string WriteMockServiceFabricModule(string rootDirectory, string moduleContent)
    {
        var modulesRoot = Path.Combine(rootDirectory, $"Modules-{Guid.NewGuid():N}");
        var moduleDir = Path.Combine(modulesRoot, "ServiceFabric");
        Directory.CreateDirectory(moduleDir);
        File.WriteAllText(Path.Combine(moduleDir, "ServiceFabric.psm1"), moduleContent, Utf8NoBom);
        return modulesRoot;
    }

    private static void PrependPsModulePath(string modulesRoot, string? originalPsModulePath)
    {
        var combined = string.IsNullOrWhiteSpace(originalPsModulePath)
            ? modulesRoot
            : $"{modulesRoot}{Path.PathSeparator}{originalPsModulePath}";
        Environment.SetEnvironmentVariable("PSModulePath", combined);
    }

    private static string BuildStrictInterceptorModule(string logFile)
    {
        var escapedLog = logFile.Replace("'", "''", StringComparison.Ordinal);
        return $$"""
            $script:InterceptLog = '{{escapedLog}}'
            function Write-Intercept([string] $Name) {
                [IO.File]::AppendAllText($script:InterceptLog, "$Name`r`n")
                throw "Intercepted disallowed Service Fabric operation: $Name"
            }
            function Connect-ServiceFabricCluster { Write-Intercept 'Connect-ServiceFabricCluster' }
            function Get-ServiceFabricNodeConfiguration { Write-Intercept 'Get-ServiceFabricNodeConfiguration' }
            function New-ServiceFabricNodeConfiguration { Write-Intercept 'New-ServiceFabricNodeConfiguration' }
            function Remove-ServiceFabricNodeConfiguration { Write-Intercept 'Remove-ServiceFabricNodeConfiguration' }
            function Copy-ServiceFabricApplicationPackage { Write-Intercept 'Copy-ServiceFabricApplicationPackage' }
            function Register-ServiceFabricApplicationType { Write-Intercept 'Register-ServiceFabricApplicationType' }
            function New-ServiceFabricApplication { Write-Intercept 'New-ServiceFabricApplication' }
            """;
    }

    private static string BuildHealthyObserveModule(string mutationLogFile)
    {
        var escapedLog = mutationLogFile.Replace("'", "''", StringComparison.Ordinal);
        return $$"""
            $script:MutationLog = '{{escapedLog}}'
            $script:PartId = [guid]'33333333-3333-3333-3333-333333333333'
            function Record-Mutation([string] $Name) {
                [IO.File]::AppendAllText($script:MutationLog, "$Name`r`n")
                throw "Unexpected mutation in Observe mode: $Name"
            }
            function Get-ItemProperty {
                param([string] $LiteralPath)
                if ($LiteralPath -eq 'HKLM:\SOFTWARE\Microsoft\Service Fabric') {
                    return [pscustomobject]@{}
                }
                return Microsoft.PowerShell.Management\Get-ItemProperty @PSBoundParameters
            }
            function Connect-ServiceFabricCluster {
                param($ConnectionEndpoint, $ConnectionInitializationTimeoutInSec, $TimeoutSec)
            }
            function Get-ServiceFabricClusterHealth {
                return [pscustomobject]@{ AggregatedHealthState = 'Ok' }
            }
            function Get-ServiceFabricServiceHealth {
                param([uri] $ServiceName)
                return [pscustomobject]@{ AggregatedHealthState = 'Ok' }
            }
            function Get-ServiceFabricNode {
                return @(
                    [pscustomobject]@{
                        NodeName = '_Node_0'
                        NodeType = 'Worker'
                        NodeStatus = 'Up'
                        IpAddressOrFQDN = '127.0.0.1'
                    }
                )
            }
            function Get-ServiceFabricNodeHealth {
                param([string] $NodeName)
                return [pscustomobject]@{ AggregatedHealthState = 'Ok' }
            }
            function Get-ServiceFabricApplication {
                return @(
                    [pscustomobject]@{
                        ApplicationName = [uri]'fabric:/FabricLiftGuest'
                        ApplicationStatus = 'Ready'
                    }
                )
            }
            function Get-ServiceFabricApplicationHealth {
                param([uri] $ApplicationName)
                return [pscustomobject]@{ AggregatedHealthState = 'Ok' }
            }
            function Get-ServiceFabricService {
                param([uri] $ApplicationName)
                return @([pscustomobject]@{ ServiceName = [uri]'fabric:/FabricLiftGuest/Guest' })
            }
            function Get-ServiceFabricServiceDescription {
                param([uri] $ServiceName)
                return [pscustomobject]@{
                    Kind = 'Stateless'
                    InstanceCount = 1
                    PartitionSchemeDescription = [pscustomobject]@{ Scheme = 'Singleton' }
                }
            }
            function Get-ServiceFabricPartition {
                param([uri] $ServiceName)
                return @(
                    [pscustomobject]@{
                        PartitionInformation = [pscustomobject]@{ Id = $script:PartId }
                        PartitionStatus = 'Ready'
                        ServiceKind = 'Stateless'
                        InstanceCount = 1
                    }
                )
            }
            function Get-ServiceFabricDeployedReplica {
                param([string] $NodeName, [uri] $ApplicationName)
                return @(
                    [pscustomobject]@{
                        ServiceName = [uri]'fabric:/FabricLiftGuest/Guest'
                        ReplicaStatus = 'Ready'
                        PartitionId = $script:PartId
                        InstanceId = [int64]1
                    }
                )
            }
            function New-ServiceFabricNodeConfiguration { Record-Mutation 'New-ServiceFabricNodeConfiguration' }
            function Remove-ServiceFabricNodeConfiguration { Record-Mutation 'Remove-ServiceFabricNodeConfiguration' }
            function Copy-ServiceFabricApplicationPackage { Record-Mutation 'Copy-ServiceFabricApplicationPackage' }
            function Register-ServiceFabricApplicationType { Record-Mutation 'Register-ServiceFabricApplicationType' }
            function New-ServiceFabricApplication { Record-Mutation 'New-ServiceFabricApplication' }
            """;
    }

    private sealed record SampleWorkspace(
        string RootDirectory,
        string GuestExecutableDirectory,
        string GuestProjectPath,
        string SecondProjectPath
    );

    private sealed record ThreeAppWorkspace(
        string FirstProjectPath,
        string BrokenSecondProjectPath,
        string ThirdProjectPath
    );
}
