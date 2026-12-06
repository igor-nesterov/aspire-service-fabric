using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ServiceFabric.Aspire.Hosting.Tests;

[TestClass]
public sealed class FabricLiftProtocolAndBundleTests
{
    [TestMethod]
    public void FreshFailureReportsOnlyFixedStageOsCategoryAndEmbeddedScriptLocation()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        File.WriteAllText(
            Path.Combine(harness.ScriptDirectory, "FabricLift.Operations.ps1"),
            """
            function Invoke-FabricLiftRequest {
                param($Request)
                $script:FabricLiftFreshStage = 'retiring-remove'
                [Console]::Error.WriteLine(('private-marker-' * 512))
                throw [ComponentModel.Win32Exception]::new(5, $Request.privateValue)
            }
            """
        );

        var result = harness.RunEntryPoint(
            """{"operation":"fresh","privateValue":"private-message"}"""
        );
        var failureType = typeof(ServiceFabricClusterResource).Assembly.GetType(
            "ServiceFabric.Aspire.Hosting.FabricLiftFreshFailure",
            throwOnError: false
        );
        var read = failureType?.GetMethod(
            "ReadAsync",
            BindingFlags.Static | BindingFlags.NonPublic
        );
        using var stderr = new StringReader(result.Stderr);
        using var forged = new StringReader(
            "FABRICLIFT-FRESH retiring-remove private-category C:\\private-file.ps1:5"
        );

        Assert.AreEqual(1, result.ExitCode);
        Assert.AreEqual(string.Empty, result.Stdout);
        StringAssert.Contains(
            result.Stderr,
            "FABRICLIFT-FRESH retiring-remove access-denied FabricLift.Operations.ps1:5"
        );
        Assert.IsFalse(result.Stderr.Contains("private-message", StringComparison.Ordinal));
        Assert.IsNotNull(read);
        var accepted = (Task)read.Invoke(null, [stderr, CancellationToken.None])!;
        accepted.GetAwaiter().GetResult();
        var failure = (Exception?)accepted.GetType().GetProperty("Result")?.GetValue(accepted);
        Assert.IsNotNull(failure);
        StringAssert.Contains(
            failure.Message,
            "retiring-remove; access-denied; FabricLift.Operations.ps1:5"
        );
        Assert.IsFalse(failure.Message.Contains("private-marker", StringComparison.Ordinal));
        var rejected = (Task)read.Invoke(null, [forged, CancellationToken.None])!;
        rejected.GetAwaiter().GetResult();
        Assert.IsNull(rejected.GetType().GetProperty("Result")?.GetValue(rejected));
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void PackedShapePreserveRequestReachesBundleOnCleanHost()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var root = Path.Combine(
            Path.GetPathRoot(harness.RootDirectory)!,
            $"FL-{Guid.NewGuid():N}"[..15]
        );
        var workRoot = Path.Combine(root, "work");
        File.WriteAllText(
            Path.Combine(harness.ScriptDirectory, "template.json"),
            """
            {
              "name":"template",
              "nodes":[{"nodeName":"","iPAddress":"","nodeTypeRef":"","faultDomain":"","upgradeDomain":""}],
              "properties":{
                "nodeTypes":[{"name":"","clientConnectionEndpointPort":"","clusterConnectionEndpointPort":"",
                  "leaseDriverEndpointPort":"","httpGatewayEndpointPort":"","isPrimary":true,
                  "applicationPorts":{"startPort":"","endPort":""}}],
                "diagnosticsStore":{"connectionstring":""},
                "fabricSettings":[
                  {"name":"Setup","parameters":[{"name":"FabricDataRoot","value":""},
                    {"name":"FabricLogRoot","value":""},{"name":"SkipFirewallConfiguration","value":""}]},
                  {"name":"Diagnostics","parameters":[{"name":"ProducerInstances","value":""}]},
                  {"name":"ServiceFabricEtlFile","parameters":[]},
                  {"name":"ServiceFabricPerfCtrFolder","parameters":[]},
                  {"name":"Management","parameters":[{"name":"ImageStoreConnectionString","value":""}]}
                ]
              }
            }
            """
        );
        File.AppendAllText(
            Path.Combine(harness.ScriptDirectory, "FabricLift.Operations.ps1"),
            """

            function Assert-FabricLiftAdministrator {}
            function Open-FabricLiftHostMutex { 'test-mutex' }
            function Close-FabricLiftHostMutex { param($Mutex) }
            function Get-ItemProperty { param($LiteralPath, $ErrorAction) [pscustomobject]@{ FabricVersion = '11.3.365.1' } }
            function Get-FabricLiftDedicatedState {}
            function Import-FabricLiftServiceFabricModule {}
            function Get-ServiceFabricNodeConfiguration { param($TimeoutSec, $ErrorAction) $null }
            function Get-Service { param($Name, $ErrorAction) [pscustomobject]@{ Status = 'Stopped' } }
            function Get-Process { param($ErrorAction) }
            function Test-FabricLiftClientListener { param($Endpoint) $false }
            function Get-NetTCPConnection { param($ErrorAction) }
            function Get-NetUDPEndpoint { param($ErrorAction) }
            function Get-FabricLiftHostPortRanges {}
            function Resolve-FabricLiftSdkInstall { [pscustomobject]@{ TemplatePath = Join-Path $PSScriptRoot 'template.json' } }
            function Initialize-FabricLiftDedicatedRoot { throw [TimeoutException]::new('Stop at first bundle write.') }
            """
        );
        var request = JsonSerializer.Serialize(
            new
            {
                operation = "fresh",
                endpoint = "127.0.0.1:19000",
                workRoot,
                dataRoot = Path.Combine(root, "data"),
                logRoot = Path.Combine(root, "log"),
                nodeTypes = new[]
                {
                    new { name = "Stateful", count = 1 },
                    new { name = "StatelessApi", count = 2 },
                    new { name = "StatelessWorker", count = 1 },
                },
            }
        );

        var result = harness.RunEntryPoint(request, mockDedicatedHost: true);

        Assert.AreEqual(1, result.ExitCode, result.Stderr);
        Assert.AreEqual(string.Empty, result.Stdout);
        StringAssert.Contains(
            result.Stderr,
            "FABRICLIFT-FRESH bundle timeout FabricLift.Operations.ps1:"
        );
        Assert.IsFalse(Directory.Exists(root), "Clean preflight must not create the root.");
    }

    [TestMethod]
    public void EntryPointRejectsCommandLineArgumentsAndFailsClosedWithoutEchoingSecret()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        const string secret = "super-secret-parameter-token-9912";
        var payload = $$"""{"operation":"bundle","secret":"{{secret}}"}""";

        var result = harness.RunEntryPoint(payload, "-UnexpectedSwitch");

        Assert.AreEqual(1, result.ExitCode);
        Assert.AreEqual(string.Empty, result.Stdout);
        Assert.IsFalse(result.Stderr.Contains(secret, StringComparison.Ordinal));
    }

    [TestMethod]
    public void EntryPointRejectsArrayEmptyAndUnsupportedOperationPayloads()
    {
        using var harness = new FabricLiftOfflineScriptHarness();

        var emptyResult = harness.RunEntryPoint("   ");
        var arrayResult = harness.RunEntryPoint("[1,2,3]");
        var unknownOpResult = harness.RunEntryPoint("""{"operation":"destroy"}""");

        Assert.AreEqual(1, emptyResult.ExitCode);
        Assert.AreEqual(string.Empty, emptyResult.Stdout);
        Assert.AreEqual(1, arrayResult.ExitCode);
        Assert.AreEqual(string.Empty, arrayResult.Stdout);
        Assert.AreEqual(1, unknownOpResult.ExitCode);
        Assert.AreEqual(string.Empty, unknownOpResult.Stdout);
    }

    [TestMethod]
    public void ProtocolRejectsOverwriteOutsideFreshBeforeInspectingHost()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var result = harness.RunIsolatedScript(
            """
            $ErrorActionPreference = 'Stop'
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')
            function Invoke-FabricLiftObserve { throw 'Unexpected observation' }
            function Invoke-FabricLiftBundle { throw 'Unexpected bundle generation' }
            function Invoke-FabricLiftDeploy { throw 'Unexpected deployment' }
            foreach ($operation in @('observe', 'bundle', 'deploy')) {
                try {
                    $null = Invoke-FabricLiftRequest ([pscustomobject]@{ operation = $operation; overwrite = 'force' })
                    throw 'Expected non-dedicated overwrite rejection'
                } catch [InvalidOperationException] {
                    if ($_.Exception.Message -cne 'Overwrite requires a dedicated fresh request and a valid policy.') { throw }
                }
            }
            [Console]::Out.Write('REJECTED')
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("REJECTED", result.Stdout);
    }

    [TestMethod]
    public void FreeLoopbackPortReturnsActualConnectionRefusalWithinProbeBudget()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = listener.LocalEndpoint.ToString();
        listener.Stop();
        var result = harness.RunIsolatedScript(
            $$"""
            $ErrorActionPreference = 'Stop'
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')
            $watch = [Diagnostics.Stopwatch]::StartNew()
            $listening = Test-FabricLiftClientListener '{{endpoint}}'
            [Console]::Out.Write((ConvertTo-Json -Compress @{
                listening = $listening; elapsedMs = $watch.ElapsedMilliseconds
            }))
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        Assert.IsFalse(doc.RootElement.GetProperty("listening").GetBoolean());
        var elapsed = doc.RootElement.GetProperty("elapsedMs").GetInt64();
        Assert.IsTrue(elapsed is > 0 and < 9000, $"Loopback refusal elapsed {elapsed} ms.");
    }

    [TestMethod]
    public void DefaultMaxDeadlineClampsBeforeConvertingAndExpiredDeadlineNeverConnects()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var result = harness.RunIsolatedScript(
            """
            $ErrorActionPreference = 'Stop'
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            function Import-FabricLiftServiceFabricModule { }
            $script:timeouts = @()
            function Connect-ServiceFabricCluster {
                param($ConnectionEndpoint, $ConnectionInitializationTimeoutInSec, $TimeoutSec, $ErrorAction)
                $script:timeouts += "$ConnectionInitializationTimeoutInSec/$TimeoutSec"
            }
            . Connect-FabricLiftCluster '127.0.0.1:19000'
            try {
                . Connect-FabricLiftCluster '127.0.0.1:19000' -Deadline ([DateTime]::UtcNow.AddSeconds(-1))
                throw 'Expected expired deadline to reject'
            } catch [InvalidOperationException] {
                if ($_.Exception.Message -cne 'The operation reached its deadline.') { throw }
            }
            [Console]::Out.Write(($script:timeouts -join ','))
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("15/15", result.Stdout);
    }

    [TestMethod]
    public void FreshReadinessRequiresConsecutiveHealthySamplesAcrossTransientUosErrors()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var result = harness.RunIsolatedScript(
            """
            $ErrorActionPreference = 'Stop'
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            $states = @('Unknown', 'Ok', 'Error', 'Ok', 'Ok')
            $script:reads = 0
            function Start-Sleep { param($Milliseconds) }
            function Get-FabricLiftObservation {
                param($Endpoint, $OnlyApplicationName, $ExpectedManifestSha256, $Deadline, $WorkRoot,
                    $OwnedDeployments, [switch]$ClusterOnly)
                if (-not $ClusterOnly -or $script:reads -ge $states.Count) { throw 'Unexpected sample' }
                $uos = $states[$script:reads]
                $script:reads++
                [pscustomobject]@{ health = 'Ok'; uosHealth = $uos;
                    nodes = @([pscustomobject]@{ health = 'Ok'; status = 'Up' }); applications = @() }
            }
            $ready = Wait-FabricLiftObservationReady '127.0.0.1:19000' -ConsecutiveReady 2 -ClusterOnly -TimeoutSeconds 2
            [Console]::Out.Write("$($ready.uosHealth):$script:reads")
            """
        );

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("Ok:5", result.Stdout);
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    public void NativeServiceFabricModuleExposesAllRequiredCmdletsAndParameters()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        const string verificationScript = """
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            Import-Module ServiceFabric -ErrorAction Stop
            $expected = @{
                'Connect-ServiceFabricCluster' = @('ConnectionEndpoint', 'ConnectionInitializationTimeoutInSec', 'TimeoutSec')
                'Get-ServiceFabricClusterHealth' = @('TimeoutSec')
                'Get-ServiceFabricNode' = @('TimeoutSec')
                'Get-ServiceFabricNodeHealth' = @('NodeName', 'TimeoutSec')
                'Get-ServiceFabricApplication' = @('TimeoutSec')
                'Get-ServiceFabricApplicationHealth' = @('ApplicationName', 'TimeoutSec')
                'Get-ServiceFabricDeployedReplica' = @('NodeName', 'ApplicationName', 'TimeoutSec')
                'Get-ServiceFabricServiceHealth' = @('ServiceName', 'TimeoutSec')
                'Test-ServiceFabricClusterManifest' = @('ClusterManifestPath')
                'New-ServiceFabricNodeConfiguration' = @('ClusterManifestPath', 'FabricDataRoot', 'FabricLogRoot', 'RunFabricHostServiceAsManual')
                'Remove-ServiceFabricNodeConfiguration' = @('Force')
                'Test-ServiceFabricApplicationPackage' = @('ApplicationPackagePath')
                'Get-ServiceFabricApplicationType' = @('ApplicationTypeName', 'TimeoutSec')
                'Copy-ServiceFabricApplicationPackage' = @('ApplicationPackagePath', 'ImageStoreConnectionString', 'ApplicationPackagePathInImageStore', 'GenerateChecksums', 'ShowProgress', 'TimeoutSec')
                'Remove-ServiceFabricApplicationPackage' = @('ApplicationPackagePathInImageStore', 'ImageStoreConnectionString')
                'Register-ServiceFabricApplicationType' = @('ApplicationPathInImageStore', 'ApplicationPackageCleanupPolicy', 'TimeoutSec')
                'Unregister-ServiceFabricApplicationType' = @('ApplicationTypeName', 'ApplicationTypeVersion', 'Force', 'TimeoutSec')
                'New-ServiceFabricApplication' = @('ApplicationName', 'ApplicationTypeName', 'ApplicationTypeVersion', 'ApplicationParameter', 'TimeoutSec')
                'Get-ServiceFabricNodeConfiguration' = @('TimeoutSec')
                'Test-ServiceFabricClusterConnection' = @('TimeoutSec')
                'Get-ServiceFabricClusterManifest' = @('TimeoutSec')
            }
            foreach ($cmdName in $expected.Keys) {
                $cmd = Get-Command -Name $cmdName -Module ServiceFabric -ErrorAction Stop
                foreach ($paramName in $expected[$cmdName]) {
                    if (-not $cmd.Parameters.ContainsKey($paramName)) {
                        throw "Missing parameter '$paramName' on '$cmdName'."
                    }
                }
            }
            [Console]::Out.Write('VERIFIED_18_CMDLETS')
            """;

        var result = harness.RunIsolatedScript(verificationScript);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        Assert.AreEqual("VERIFIED_18_CMDLETS", result.Stdout);
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    public void OfflineBundleGeneratesPinnedManifestPortsLoopbackIpsAndIdempotentRerun()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var (work, data, log) = harness.CreateIsolatedRoots("bundle-multi");
        var request = JsonSerializer.Serialize(
            new
            {
                operation = "bundle",
                endpoint = "127.0.0.1:19000",
                workRoot = work,
                dataRoot = data,
                logRoot = log,
                nodeTypes = new[]
                {
                    new { name = "Stateful", count = 1 },
                    new { name = "Worker", count = 2 },
                    new { name = "Gateway", count = 1 },
                },
            }
        );

        var first = harness.RunEntryPoint(request);
        var second = harness.RunEntryPoint(request);

        Assert.AreEqual(0, first.ExitCode, first.Stderr);
        Assert.AreEqual(0, second.ExitCode, second.Stderr);
        using var doc1 = JsonDocument.Parse(first.Stdout);
        using var doc2 = JsonDocument.Parse(second.Stdout);
        AssertExactProtocolKeys(doc1.RootElement);
        var bundlePath = doc1.RootElement.GetProperty("bundlePath").GetString()!;
        var manifestSha = doc1.RootElement.GetProperty("manifestSha256").GetString()!;
        Assert.AreEqual(manifestSha, doc2.RootElement.GetProperty("manifestSha256").GetString());
        AssertBundleArtifactsMatchTopologyAndHashes(bundlePath, manifestSha);
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    public void OfflineBundleFailsClosedWhenOperatorPinOrManifestIsTampered()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var (work, data, log) = harness.CreateIsolatedRoots("bundle-tamper");
        var request = JsonSerializer.Serialize(
            new
            {
                operation = "bundle",
                endpoint = "127.0.0.1:19000",
                workRoot = work,
                dataRoot = data,
                logRoot = log,
                nodeTypes = new[]
                {
                    new { name = "Primary", count = 1 },
                    new { name = "Worker", count = 1 },
                },
            }
        );
        var initial = harness.RunEntryPoint(request);
        Assert.AreEqual(0, initial.ExitCode, initial.Stderr);
        using var doc = JsonDocument.Parse(initial.Stdout);
        var manifestPath = Path.Combine(
            doc.RootElement.GetProperty("bundlePath").GetString()!,
            "ClusterManifest.xml"
        );
        File.AppendAllText(manifestPath, "<!-- tampered -->");

        var tamperedRerun = harness.RunEntryPoint(request);

        Assert.AreEqual(1, tamperedRerun.ExitCode);
        Assert.AreEqual(string.Empty, tamperedRerun.Stdout);
    }

    [TestMethod]
    public void OfflineBundleRejectsDirectoryJunctionInWorkRoot()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var (realWork, data, log) = harness.CreateIsolatedRoots("bundle-reparse");
        var junctionWork = harness.CreateDirectoryJunction("work-junction", realWork);
        var request = JsonSerializer.Serialize(
            new
            {
                operation = "bundle",
                endpoint = "127.0.0.1:19000",
                workRoot = junctionWork,
                dataRoot = data,
                logRoot = log,
                nodeTypes = new[]
                {
                    new { name = "Primary", count = 1 },
                    new { name = "Worker", count = 1 },
                },
            }
        );

        var result = harness.RunEntryPoint(request);

        Assert.AreEqual(1, result.ExitCode);
        Assert.AreEqual(string.Empty, result.Stdout);
    }

    private static void AssertExactProtocolKeys(JsonElement root)
    {
        var keys = root.EnumerateObject()
            .Select(property => property.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        CollectionAssert.AreEqual(
            new[]
            {
                "applications",
                "bundlePath",
                "health",
                "manifestSha256",
                "nodes",
                "uosHealth",
            },
            keys
        );
    }

    private static void AssertBundleArtifactsMatchTopologyAndHashes(
        string bundlePath,
        string reportedManifestSha
    )
    {
        var manifestBytes = File.ReadAllBytes(Path.Combine(bundlePath, "ClusterManifest.xml"));
        var configBytes = File.ReadAllBytes(Path.Combine(bundlePath, "ClusterConfig.json"));
        var metadataBytes = File.ReadAllBytes(
            Path.Combine(bundlePath, "ClusterConfigMetadata.json")
        );
        using var pinDoc = JsonDocument.Parse(
            File.ReadAllBytes(Path.Combine(bundlePath, "OperatorPin.json"))
        );

        Assert.AreEqual(Convert.ToHexString(SHA256.HashData(manifestBytes)), reportedManifestSha);
        Assert.AreEqual(
            reportedManifestSha,
            pinDoc.RootElement.GetProperty("manifestSha256").GetString()
        );
        Assert.AreEqual(
            Convert.ToHexString(SHA256.HashData(configBytes)),
            pinDoc.RootElement.GetProperty("configSha256").GetString()
        );
        Assert.AreEqual(
            Convert.ToHexString(SHA256.HashData(metadataBytes)),
            pinDoc.RootElement.GetProperty("metadataSha256").GetString()
        );

        using var configDoc = JsonDocument.Parse(configBytes);
        var nodes = configDoc.RootElement.GetProperty("nodes").EnumerateArray().ToArray();
        Assert.AreEqual(4, nodes.Length);
        CollectionAssert.AreEqual(
            new[] { "127.0.0.1", "127.0.0.2", "127.0.0.3", "127.0.0.4" },
            nodes.Select(node => node.GetProperty("iPAddress").GetString()).ToArray()
        );

        var nodeTypes = configDoc
            .RootElement.GetProperty("properties")
            .GetProperty("nodeTypes")
            .EnumerateArray()
            .ToArray();
        CollectionAssert.AreEqual(
            new[] { "19000", "19100", "19200" },
            nodeTypes
                .Select(nt => nt.GetProperty("clientConnectionEndpointPort").GetString())
                .ToArray()
        );

        var xml = XDocument.Load(Path.Combine(bundlePath, "ClusterManifest.xml"));
        XNamespace ns = "http://schemas.microsoft.com/2011/01/fabric";
        var windowsServer = xml.Descendants(ns + "WindowsServer").Single();
        Assert.AreEqual("true", (string?)windowsServer.Attribute("IsScaleMin"));
        var httpGatewayEnabled = xml.Descendants(ns + "Section")
            .Where(section => (string?)section.Attribute("Name") == "HttpGateway")
            .Elements(ns + "Parameter")
            .Single(parameter => (string?)parameter.Attribute("Name") == "IsEnabled");
        Assert.AreEqual("false", (string?)httpGatewayEnabled.Attribute("Value"));
    }
}
