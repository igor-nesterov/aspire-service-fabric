using System.Diagnostics;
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
        foreach (var projectFolder in new[] { "FabricLift.GuestApp", "FabricLift.SecondApp" })
        {
            var sampleConstraintProperty = ReadSampleGuestPlacementPropertyName(
                repoRoot,
                projectFolder
            );
            CollectionAssert.Contains(
                workerProperties,
                sampleConstraintProperty,
                $"Sample {projectFolder} GuestPlacement references placement property '{sampleConstraintProperty}', which is absent from generated Worker PlacementProperties ({string.Join(", ", workerProperties)})."
            );
        }
    }

    [TestMethod]
    [TestCategory("NativeOnly")]
    public async Task SampleProjectsPackageGuestExecutableAndProduceStableDeploymentHashAcrossReruns()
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
        var unstagedGuest = Path.Combine(
            repoRoot,
            "samples",
            "FabricLift.GuestApp",
            "ApplicationPackageRoot"
        );
        var unstagedSecond = Path.Combine(
            repoRoot,
            "samples",
            "FabricLift.SecondApp",
            "ApplicationPackageRoot"
        );

        var firstRun = await PrepareSamplePackagesAsync(
            harness,
            guestProject,
            secondProject,
            unstagedGuest,
            unstagedSecond
        );
        var secondRun = await PrepareSamplePackagesAsync(
            harness,
            guestProject,
            secondProject,
            unstagedGuest,
            unstagedSecond
        );

        Assert.IsFalse(
            Directory.Exists(Path.Combine(repoRoot, "samples", "FabricLift.GuestApp", "pkg")),
            "Sample packaging must not populate default samples/FabricLift.GuestApp/pkg."
        );
        Assert.IsFalse(
            Directory.Exists(Path.Combine(repoRoot, "samples", "FabricLift.SecondApp", "pkg")),
            "Sample packaging must not populate default samples/FabricLift.SecondApp/pkg."
        );
        Assert.AreEqual("FabricLiftGuestType", firstRun.Guest.TypeName);
        Assert.AreEqual("1.0.0", firstRun.Guest.TypeVersion);
        Assert.AreEqual("FabricLiftSecondType", firstRun.Second.TypeName);
        Assert.AreEqual("1.0.0", firstRun.Second.TypeVersion);
        Assert.AreEqual(firstRun.Guest.PackageSha256, secondRun.Guest.PackageSha256);
        Assert.AreEqual(firstRun.Second.PackageSha256, secondRun.Second.PackageSha256);
        Assert.AreEqual(firstRun.Guest.TreeSha256, secondRun.Guest.TreeSha256);
        Assert.AreEqual(firstRun.Second.TreeSha256, secondRun.Second.TreeSha256);
        Assert.AreEqual(firstRun.Guest.ManifestSha256, secondRun.Guest.ManifestSha256);
        Assert.AreEqual(firstRun.Second.ManifestSha256, secondRun.Second.ManifestSha256);
        Assert.AreEqual(firstRun.Guest.ParametersSha256, secondRun.Guest.ParametersSha256);
        Assert.AreEqual(firstRun.Second.ParametersSha256, secondRun.Second.ParametersSha256);
        Assert.AreNotEqual(firstRun.Guest.PackageSha256, firstRun.Second.PackageSha256);
        Assert.AreNotEqual(firstRun.Guest.ParametersSha256, firstRun.Second.ParametersSha256);
    }

    private static async Task<(
        SampleReceipt Guest,
        SampleReceipt Second
    )> PrepareSamplePackagesAsync(
        FabricLiftOfflineScriptHarness harness,
        string guestProject,
        string secondProject,
        string unstagedGuest,
        string unstagedSecond
    )
    {
        var outputRoot = Path.Combine(
            harness.RootDirectory,
            "Private Package Output",
            Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(outputRoot);
        var guestOutput = Path.Combine(outputRoot, "guest");
        var secondOutput = Path.Combine(outputRoot, "second");
        await InvokeOfficialPackageAsync(guestProject, guestOutput).ConfigureAwait(false);
        await InvokeOfficialPackageAsync(secondProject, secondOutput).ConfigureAwait(false);

        Assert.IsFalse(
            Directory.Exists(Path.Combine(Path.GetDirectoryName(guestProject)!, "pkg", "Release")),
            "Official Package command must not populate the sample's default package output."
        );
        Assert.IsFalse(
            Directory.Exists(Path.Combine(Path.GetDirectoryName(secondProject)!, "pkg", "Release")),
            "Official Package command must not populate the sample's default package output."
        );

        return (
            InspectStagedPackage(
                harness,
                guestOutput,
                "FabricLiftGuestType",
                "NodeTypeName == StatelessApi",
                unstagedGuest
            ),
            InspectStagedPackage(
                harness,
                secondOutput,
                "FabricLiftSecondType",
                "NodeTypeName == StatelessWorker",
                unstagedSecond
            )
        );
    }

    private static SampleReceipt InspectStagedPackage(
        FabricLiftOfflineScriptHarness harness,
        string packagePath,
        string expectedType,
        string placementOverride,
        string unstagedSource
    )
    {
        var appManifest = Path.Combine(packagePath, "ApplicationManifest.xml");
        var serviceManifest = Path.Combine(packagePath, "GuestService", "ServiceManifest.xml");
        var exePath = Path.Combine(packagePath, "GuestService", "Code", "FabricLift.Guest.exe");
        var dllPath = Path.Combine(packagePath, "GuestService", "Code", "FabricLift.Guest.dll");

        Assert.IsTrue(File.Exists(appManifest), "Missing staged ApplicationManifest.xml.");
        Assert.IsTrue(
            File.Exists(serviceManifest),
            "Missing staged GuestService/ServiceManifest.xml."
        );
        Assert.IsTrue(
            File.Exists(exePath),
            "Missing staged GuestService/Code/FabricLift.Guest.exe."
        );
        Assert.IsTrue(
            File.Exists(dllPath),
            "Missing staged GuestService/Code/FabricLift.Guest.dll."
        );

        var exeHeader = new byte[2];
        using (var stream = File.OpenRead(exePath))
        {
            Assert.AreEqual(2, stream.Read(exeHeader, 0, 2));
        }

        Assert.AreEqual((byte)'M', exeHeader[0]);
        Assert.AreEqual((byte)'Z', exeHeader[1]);
        Assert.IsTrue(new FileInfo(dllPath).Length > 0);

        var escapedPkg = packagePath.Replace("'", "''", StringComparison.Ordinal);
        var escapedUnstaged = unstagedSource.Replace("'", "''", StringComparison.Ordinal);
        var escapedPlacement = placementOverride.Replace("'", "''", StringComparison.Ordinal);
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            Set-StrictMode -Version 2.0
            . (Join-Path $PWD 'FabricLift.Common.ps1')
            . (Join-Path $PWD 'FabricLift.Bundle.ps1')
            . (Join-Path $PWD 'FabricLift.Operations.ps1')
            $install = Resolve-FabricLiftSdkInstall
            Import-Module -Name (Join-Path $install.CodePath 'ServiceFabric.psd1') -Force
            $unstagedValid = $false
            try {
                $unstagedValid = [bool](Test-ServiceFabricApplicationPackage -ApplicationPackagePath '{{escapedUnstaged}}')
            } catch {
                $unstagedValid = $false
            }
            $pkg = '{{escapedPkg}}'
            $stagedValid = [bool](Test-ServiceFabricApplicationPackage -ApplicationPackagePath $pkg `
                -ApplicationParameter @{ GuestPlacement = '{{escapedPlacement}}' })
            $identity = Get-FabricLiftApplicationManifestIdentity $pkg
            $manifest = Read-FabricLiftXmlFile (Join-Path $pkg 'ApplicationManifest.xml')
            $manifestHash = Get-FabricLiftProvisionedManifestHash $manifest 'ApplicationManifestType' $install.CodePath
            $resolved = Resolve-FabricLiftPackageParameters $identity @{ GuestPlacement = '{{escapedPlacement}}' }
            $paramHash = Get-FabricLiftParameterHash $resolved
            $treeHash = Get-FabricLiftDirectoryHash $pkg
            [Console]::Out.Write((ConvertTo-Json @{
                unstagedValid = $unstagedValid
                stagedValid = $stagedValid
                treeHash = $treeHash
                manifestHash = $manifestHash
                paramHash = $paramHash
            } -Compress))
            """;

        var result = harness.RunIsolatedScript(script);
        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        using var doc = JsonDocument.Parse(result.Stdout);
        Assert.IsFalse(
            doc.RootElement.GetProperty("unstagedValid").GetBoolean(),
            "Unstaged ApplicationPackageRoot without GuestService must fail native validation."
        );
        Assert.IsTrue(
            doc.RootElement.GetProperty("stagedValid").GetBoolean(),
            "Officially packaged application must pass native validation with its parameter."
        );
        var treeHash = doc.RootElement.GetProperty("treeHash").GetString()!;
        var packageManifest = XDocument.Load(appManifest);
        var typeName = (string)packageManifest.Root!.Attribute("ApplicationTypeName")!;
        var typeVersion = (string)packageManifest.Root.Attribute("ApplicationTypeVersion")!;
        Assert.AreEqual(expectedType, typeName);
        Assert.AreEqual("1.0.0", typeVersion);

        return new SampleReceipt(
            treeHash,
            typeName,
            typeVersion,
            treeHash,
            doc.RootElement.GetProperty("manifestHash").GetString()!,
            doc.RootElement.GetProperty("paramHash").GetString()!
        );
    }

    private static async Task InvokeOfficialPackageAsync(string projectPath, string output)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(projectPath),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (
            var argument in new[]
            {
                "msbuild",
                projectPath,
                "-restore",
                "-t:Package",
                "-noAutoResponse",
                "-maxCpuCount:1",
                "-nodeReuse:false",
                "-p:UseSharedCompilation=false",
                "-p:Platform=x64",
                "-p:AddCorrelationIds=false",
                "-p:Configuration=Release",
                $"-p:PackageLocation={output}",
            }
        )
        {
            start.ArgumentList.Add(argument);
        }

        using var process =
            Process.Start(start) ?? throw new InvalidOperationException("dotnet did not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Official Service Fabric Package timed out.");
        }

        var outputText = await stdout.ConfigureAwait(false);
        var errorText = await stderr.ConfigureAwait(false);
        Assert.AreEqual(
            0,
            process.ExitCode,
            $"Official Service Fabric Package failed.{Environment.NewLine}{outputText}{errorText}"
        );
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

    private static string ReadSampleGuestPlacementPropertyName(
        string repoRoot,
        string projectFolder
    )
    {
        var manifestPath = Path.Combine(
            repoRoot,
            "samples",
            projectFolder,
            "ApplicationPackageRoot",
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

    private sealed record SampleReceipt(
        string PackageSha256,
        string TypeName,
        string TypeVersion,
        string TreeSha256,
        string ManifestSha256,
        string ParametersSha256
    );
}
