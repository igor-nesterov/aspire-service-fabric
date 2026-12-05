using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ServiceFabric.Aspire.Hosting.Tests;

[TestClass]
public sealed class FabricLiftSampleValidationTests
{
    [TestMethod]
    [TestCategory("NativeOnly")]
    public void StagedSampleGuestPackagePassesNativeValidationWhileUnstagedSourceFailsClosed()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var repoRoot = FabricLiftOfflineScriptHarness.GetRepositoryRoot();
        var unstagedSource = Path.Combine(
            repoRoot,
            "samples",
            "FabricLift.AppHost",
            "GuestPackage"
        );
        var stagedPackage = LocateStagedSampleGuestPackage(repoRoot);
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            Import-Module ServiceFabric -ErrorAction Stop
            $stagedValid = [bool](Test-ServiceFabricApplicationPackage -ApplicationPackagePath '{{stagedPackage}}')
            $unstagedValid = $false
            try {
                $unstagedValid = [bool](Test-ServiceFabricApplicationPackage -ApplicationPackagePath '{{unstagedSource}}')
            }
            catch {
                $unstagedValid = $false
            }
            [Console]::Out.Write((ConvertTo-Json @{ stagedValid = $stagedValid; unstagedValid = $unstagedValid } -Compress))
            """;

        var result = harness.RunIsolatedScript(script);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        Assert.IsTrue(doc.RootElement.GetProperty("stagedValid").GetBoolean());
        Assert.IsFalse(doc.RootElement.GetProperty("unstagedValid").GetBoolean());
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    public void SampleGuestPlacementConstraintMatchesGeneratedClusterManifestProperties()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var repoRoot = FabricLiftOfflineScriptHarness.GetRepositoryRoot();
        var (work, data, log) = harness.CreateIsolatedRoots("sample-placement");
        var bundleRequest = JsonSerializer.Serialize(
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

        var bundleResult = harness.RunEntryPoint(bundleRequest);

        Assert.AreEqual(0, bundleResult.ExitCode, bundleResult.Stderr);
        using var bundleDoc = JsonDocument.Parse(bundleResult.Stdout);
        var clusterManifestPath = Path.Combine(
            bundleDoc.RootElement.GetProperty("bundlePath").GetString()!,
            "ClusterManifest.xml"
        );
        var workerProperties = ReadNodeTypePlacementProperties(clusterManifestPath, "Worker");
        var sampleConstraintProperty = ReadSampleGuestPlacementPropertyName(repoRoot);
        CollectionAssert.Contains(
            workerProperties,
            sampleConstraintProperty,
            $"Sample GuestPlacement references placement property '{sampleConstraintProperty}', which is absent from generated Worker PlacementProperties ({string.Join(", ", workerProperties)})."
        );
    }

    private static string LocateStagedSampleGuestPackage(string repoRoot)
    {
        var testOutput = new DirectoryInfo(
            Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory)
        );
        var configuration =
            testOutput.Parent?.Name
            ?? throw new InvalidOperationException(
                "Test output configuration could not be determined."
            );
        var stagedPackage = Path.Combine(
            repoRoot,
            "samples",
            "FabricLift.AppHost",
            "bin",
            configuration,
            testOutput.Name,
            "GuestPackage"
        );
        var manifest = Path.Combine(stagedPackage, "ApplicationManifest.xml");
        var guestExecutable = Path.Combine(
            stagedPackage,
            "GuestService",
            "Code",
            "FabricLift.Guest.exe"
        );
        if (!File.Exists(manifest) || !File.Exists(guestExecutable))
        {
            throw new InvalidOperationException(
                $"Staged sample GuestPackage was not found at '{stagedPackage}'."
            );
        }

        return stagedPackage;
    }

    private static string[] ReadNodeTypePlacementProperties(
        string clusterManifestPath,
        string nodeTypeName
    )
    {
        var doc = XDocument.Load(clusterManifestPath);
        XNamespace ns = "http://schemas.microsoft.com/2011/01/fabric";
        var defined =
            doc.Descendants(ns + "NodeType")
                .Single(element =>
                    string.Equals(
                        (string?)element.Attribute("Name"),
                        nodeTypeName,
                        StringComparison.Ordinal
                    )
                )
                .Element(ns + "PlacementProperties")
                ?.Elements(ns + "Property")
                .Select(property => (string)property.Attribute("Name")!)
                .ToArray()
            ?? [];
        return [.. defined, "NodeName"];
    }

    private static string ReadSampleGuestPlacementPropertyName(string repoRoot)
    {
        var manifestPath = Path.Combine(
            repoRoot,
            "samples",
            "FabricLift.AppHost",
            "GuestPackage",
            "ApplicationManifest.xml"
        );
        var doc = XDocument.Load(manifestPath);
        XNamespace ns = "http://schemas.microsoft.com/2011/01/fabric";
        var defaultConstraint = (string)
            doc.Descendants(ns + "Parameter")
                .Single(element =>
                    string.Equals(
                        (string?)element.Attribute("Name"),
                        "GuestPlacement",
                        StringComparison.Ordinal
                    )
                )
                .Attribute("DefaultValue")!;
        return Regex.Match(defaultConstraint, @"^\s*([A-Za-z0-9_]+)\s*==").Groups[1].Value;
    }
}
