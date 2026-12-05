using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ServiceFabric.Aspire.Hosting.Tests;

[TestClass]
public sealed class FabricLiftProtocolAndBundleTests
{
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
