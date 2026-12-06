using System.Reflection;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ServiceFabric.Aspire.Hosting.Tests;

[TestClass]
public sealed class FabricLiftBuildHostTests
{
    private const string ProjectTypeName = "ServiceFabric.Aspire.Hosting.FabricLiftProject";
    private const string InstanceVersionImport = """
        <Project>
          <Import Project="$(MSBuildExtensionsPath32)\Microsoft\VisualStudio\v$(VisualStudioVersion)\Service Fabric Tools\Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.props" />
          <Import Project="$(MSBuildExtensionsPath32)\Microsoft\VisualStudio\v$(VisualStudioVersion)\Service Fabric Tools\Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.targets" />
        </Project>
        """;
    private const string PinnedVersionImport = """
        <Project>
          <Import Project="$(MSBuildExtensionsPath32)\Microsoft\VisualStudio\v17.0\Service Fabric Tools\Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.props" />
          <Import Project="$(MSBuildExtensionsPath32)\Microsoft\VisualStudio\v17.0\Service Fabric Tools\Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.targets" />
        </Project>
        """;

    [TestMethod]
    [TestCategory("Portable")]
    public void ModernPackageReferenceUsesDotnetBuildHost()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var project = WriteProject(
            harness,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <ItemGroup>
                <PackageReference Include="Microsoft.VisualStudio.Azure.Fabric.MSBuild" />
              </ItemGroup>
              <Import Project="$(PkgMicrosoft_VisualStudio_Azure_Fabric_MSBuild)\build\Microsoft.VisualStudio.Azure.Fabric.Application.targets" />
            </Project>
            """
        );

        var desktop = InvokeRequiresDesktopBuildHost(project);

        Assert.IsFalse(desktop);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void ActualLegacyImportUsesDesktopBuildHost()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var project = WriteProject(
            harness,
            """
            <Project>
              <Import Project="$(MSBuildExtensionsPath32)\Microsoft\VisualStudio\v14.0\Service Fabric Tools\Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.props" />
            </Project>
            """
        );

        var desktop = InvokeRequiresDesktopBuildHost(project);

        Assert.IsTrue(desktop);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void PackagesConfigUsesDesktopBuildHost()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var project = WriteProject(
            harness,
            """
            <Project ToolsVersion="15.0" xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
              <Import Project="..\packages\Microsoft.VisualStudio.Azure.Fabric.MSBuild.1.7.9\build\Microsoft.VisualStudio.Azure.Fabric.Application.targets" />
            </Project>
            """
        );
        File.WriteAllText(
            Path.Combine(harness.RootDirectory, "packages.config"),
            """
            <packages>
              <package id="Microsoft.VisualStudio.Azure.Fabric.MSBuild" version="1.7.9" targetFramework="net472" />
            </packages>
            """
        );

        var desktop = InvokeRequiresDesktopBuildHost(project);

        Assert.IsTrue(desktop);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void LegacyImportWithPackageReferenceStillUsesDesktopBuildHost()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var project = WriteProject(
            harness,
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <Import Project="$(MSBuildExtensionsPath32)\Microsoft\VisualStudio\v14.0\Service Fabric Tools\Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.props" />
              <ItemGroup>
                <PackageReference Include="Microsoft.VisualStudio.Azure.Fabric.MSBuild" />
              </ItemGroup>
            </Project>
            """
        );

        var desktop = InvokeRequiresDesktopBuildHost(project);

        Assert.IsTrue(desktop);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void ServiceFabricTextOutsideImportDoesNotUseDesktopBuildHost()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var project = WriteProject(
            harness,
            """
            <Project>
              <PropertyGroup>
                <Description>Service Fabric Tools package metadata</Description>
              </PropertyGroup>
            </Project>
            """
        );

        var desktop = InvokeRequiresDesktopBuildHost(project);

        Assert.IsFalse(desktop);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DiscoveredInstallationRequiresMsBuildAndServiceFabricTools()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var installation = Path.Combine(harness.RootDirectory, "VisualStudio");
        var msbuild = CreateMsBuildFixture(installation, "v17.0");
        var project = WriteProject(harness, InstanceVersionImport);

        var executable = InvokeSelectVisualStudioBuildHost(project, (installation, "17.14.1"));

        Assert.AreEqual(msbuild, executable);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void LatestInstallationWithToolsForAnotherVersionIsSkippedForMatchingInstallation()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var latest = Path.Combine(harness.RootDirectory, "Custom (latest)");
        var compatible = Path.Combine(harness.RootDirectory, "Custom (compatible)");
        CreateMsBuildFixture(latest, "v17.0");
        var expected = CreateMsBuildFixture(compatible, "v17.0");
        var project = WriteProject(harness, InstanceVersionImport);

        var executable = InvokeSelectVisualStudioBuildHost(
            project,
            (latest, "18.1.0"),
            (compatible, "17.14.1")
        );

        Assert.AreEqual(expected, executable);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void PinnedV17ImportsSkipV18InstallationWithOnlyV18Tools()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var latest = Path.Combine(harness.RootDirectory, "VS18");
        var compatible = Path.Combine(harness.RootDirectory, "VS17");
        CreateMsBuildFixture(latest, "v18.0");
        var expected = CreateMsBuildFixture(compatible, "v17.0");
        var project = WriteProject(harness, PinnedVersionImport);

        var executable = InvokeSelectVisualStudioBuildHost(
            project,
            (latest, "18.1.0"),
            (compatible, "17.14.1")
        );

        Assert.AreEqual(expected, executable);
    }

    [TestMethod]
    [TestCategory("Portable")]
    [DataRow("tools/", DisplayName = "RelativeLegacyImport")]
    [DataRow("$(MSBuildProjectDirectory)/tools/", DisplayName = "ProjectDirectoryLegacyImport")]
    [DataRow("$(MSBuildThisFileDirectory)tools/", DisplayName = "ThisFileDirectoryLegacyImport")]
    public void ResolvableProjectLocalLegacyImportDoesNotRequireIdeLocalTools(
        string importDirectory
    )
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var installation = Path.Combine(harness.RootDirectory, "Build Tools");
        var expected = CreateMsBuildFixture(installation);
        Directory.CreateDirectory(Path.Combine(harness.RootDirectory, "tools"));
        File.WriteAllText(
            Path.Combine(
                harness.RootDirectory,
                "tools",
                "Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.targets"
            ),
            string.Empty
        );
        var project = WriteProject(
            harness,
            $"""
            <Project>
              <Import Project="{importDirectory}Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.targets" />
            </Project>
            """
        );

        var executable = InvokeSelectVisualStudioBuildHost(project, (installation, "18.1.0"));

        Assert.AreEqual(expected, executable);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void CustomPropertyImportIsNotGuessedFromInstalledTools()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var installation = Path.Combine(harness.RootDirectory, "VisualStudio");
        CreateMsBuildFixture(installation, "v17.0");
        var project = WriteProject(
            harness,
            """
            <Project>
              <Import Project="$(CustomTools)\Service Fabric Tools\Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.props" />
            </Project>
            """
        );

        var error = Assert.ThrowsExactly<TargetInvocationException>(() =>
            InvokeSelectVisualStudioBuildHost(project, (installation, "17.14.1"))
        );

        StringAssert.Contains(
            error.InnerException?.Message,
            "Cannot resolve a direct Service Fabric Tools import"
        );
        StringAssert.Contains(error.InnerException?.Message, "prebuilt package");
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void PackagesConfigWithNugetImportsCanUseBuildToolsWithoutIdeLocalFabricTools()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var installation = Path.Combine(harness.RootDirectory, "Build Tools");
        var expected = CreateMsBuildFixture(installation);
        var project = WriteProject(
            harness,
            """
            <Project>
              <Import Project="packages\Microsoft.VisualStudio.Azure.Fabric.MSBuild.1.7.9\build\Microsoft.VisualStudio.Azure.Fabric.Application.targets" />
            </Project>
            """
        );
        File.WriteAllText(Path.Combine(harness.RootDirectory, "packages.config"), "<packages />");

        var executable = InvokeSelectVisualStudioBuildHost(project, (installation, "17.14.1"));

        Assert.AreEqual(expected, executable);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void InstallationWithoutServiceFabricToolsIsRejected()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var installation = Path.Combine(harness.RootDirectory, "VisualStudio");
        CreateMsBuildFixture(installation, "v17.0");
        File.Delete(
            Path.Combine(
                installation,
                "MSBuild",
                "Microsoft",
                "VisualStudio",
                "v17.0",
                "Service Fabric Tools",
                "Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.targets"
            )
        );
        var project = WriteProject(harness, PinnedVersionImport);

        var error = Assert.ThrowsExactly<TargetInvocationException>(() =>
            InvokeSelectVisualStudioBuildHost(project, (installation, "17.14.1"))
        );

        Assert.AreEqual(
            "ServiceFabric.Aspire.Hosting.FabricLiftPreparationFailure",
            error.InnerException?.GetType().FullName
        );
        Assert.AreEqual(
            "No Visual Studio installation has x64 MSBuild and all direct Service Fabric Tools imports. Install the matching tools, check import paths, or deploy a prebuilt package.",
            error.InnerException?.Message
        );
    }

    [TestMethod]
    [TestCategory("Portable")]
    [DataRow(
        "$(MSBuildExtensionsPath)/Microsoft/VisualStudio/v17.0/Service Fabric Tools/",
        DisplayName = "WhenLegacyImportUsesMsBuildExtensionsPathThenCompatibleHostSelected"
    )]
    [DataRow(
        "$(MSBuildExtensionsPath64)/Microsoft/VisualStudio/v17.0/Service Fabric Tools/",
        DisplayName = "WhenLegacyImportUsesMsBuildExtensionsPath64ThenCompatibleHostSelected"
    )]
    public void WhenPinnedLegacyImportUsesStandardExtensionPropertyThenCompatibleHostSelected(
        string importPrefix
    )
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var latest = Path.Combine(harness.RootDirectory, "VS18");
        var compatible = Path.Combine(harness.RootDirectory, "VS17");
        CreateMsBuildFixture(latest, "v18.0");
        var expected = CreateMsBuildFixture(compatible, "v17.0");
        var project = WriteProject(
            harness,
            $"""
            <Project>
              <Import Project="{importPrefix}Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.props" />
              <Import Project="{importPrefix}Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.targets" />
            </Project>
            """
        );

        var executable = InvokeSelectVisualStudioBuildHost(
            project,
            (latest, "18.1.0"),
            (compatible, "17.14.1")
        );

        Assert.AreEqual(expected, executable);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void WhenLegacyImportUsesAbsoluteLocalPathThenBuildToolsWithoutIdeFabricToolsSelected()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var installation = Path.Combine(harness.RootDirectory, "Build Tools");
        var expected = CreateMsBuildFixture(installation);
        var localTools = Path.Combine(
            harness.RootDirectory,
            "external-tools",
            "Service Fabric Tools"
        );
        Directory.CreateDirectory(localTools);
        var localProps = Path.Combine(
            localTools,
            "Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.props"
        );
        var localTargets = Path.Combine(
            localTools,
            "Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.targets"
        );
        File.WriteAllText(localProps, string.Empty);
        File.WriteAllText(localTargets, string.Empty);
        var project = WriteProject(
            harness,
            $"""
            <Project>
              <Import Project="{localProps}" />
              <Import Project="{localTargets}" />
            </Project>
            """
        );

        var executable = InvokeSelectVisualStudioBuildHost(project, (installation, "18.1.0"));

        Assert.AreEqual(expected, executable);
    }

    [TestMethod]
    [TestCategory("Portable")]
    [DataRow(
        "@(FabricToolImports)/Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.props",
        DisplayName = "WhenLegacyImportUsesItemExpressionThenHostDiscoveryRefuses"
    )]
    [DataRow(
        "%24(CustomTools)/Service Fabric Tools/Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.props",
        DisplayName = "WhenLegacyImportUsesPercentEscapeThenHostDiscoveryRefuses"
    )]
    [DataRow(
        "$(MSBuildProjectDirectory)/tools/*/Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.targets",
        DisplayName = "WhenLegacyImportUsesWildcardThenHostDiscoveryRefuses"
    )]
    [DataRow(
        "tools/Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.props;tools/other.props",
        DisplayName = "WhenLegacyImportUsesSemicolonListThenHostDiscoveryRefuses"
    )]
    [DataRow(
        @"\Service Fabric Tools\Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.props",
        DisplayName = "WhenLegacyImportUsesDriveRelativeRootThenHostDiscoveryRefuses"
    )]
    [DataRow(
        @"\\server\share\Service Fabric Tools\Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.props",
        DisplayName = "WhenLegacyImportUsesUncRootThenHostDiscoveryRefuses"
    )]
    public void WhenLegacyImportRequiresMsBuildInterpreterOrNonDriveRootThenHostDiscoveryRefuses(
        string importPath
    )
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var installation = Path.Combine(harness.RootDirectory, "VisualStudio");
        CreateMsBuildFixture(installation, "v17.0");
        var project = WriteProject(
            harness,
            $"""
            <Project>
              <Import Project="{importPath}" />
            </Project>
            """
        );

        var error = Assert.ThrowsExactly<TargetInvocationException>(() =>
            InvokeSelectVisualStudioBuildHost(project, (installation, "17.14.1"))
        );

        Assert.AreEqual(
            "ServiceFabric.Aspire.Hosting.FabricLiftPreparationFailure",
            error.InnerException?.GetType().FullName
        );
        Assert.AreEqual(
            "Cannot resolve a direct Service Fabric Tools import during host discovery. Use a direct local path or build externally and deploy a prebuilt package.",
            error.InnerException?.Message
        );
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void WhenLocalLegacyImportTraversesDirectoryJunctionThenHostDiscoveryRefusesUntrustedPath()
    {
        using var harness = new FabricLiftOfflineScriptHarness();
        var installation = Path.Combine(harness.RootDirectory, "Build Tools");
        CreateMsBuildFixture(installation);
        var outside = Path.Combine(harness.RootDirectory, "outside-tools");
        Directory.CreateDirectory(outside);
        File.WriteAllText(
            Path.Combine(outside, "Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.targets"),
            string.Empty
        );
        harness.CreateDirectoryJunction("tools", outside);
        var project = WriteProject(
            harness,
            """
            <Project>
              <Import Project="tools\Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.targets" />
            </Project>
            """
        );

        var error = Assert.ThrowsExactly<TargetInvocationException>(() =>
            InvokeSelectVisualStudioBuildHost(project, (installation, "18.1.0"))
        );

        Assert.AreEqual(
            "ServiceFabric.Aspire.Hosting.FabricLiftPreparationFailure",
            error.InnerException?.GetType().FullName
        );
        Assert.AreEqual(
            "Visual Studio Service Fabric build host path is not trusted.",
            error.InnerException?.Message
        );
    }

    private static string CreateMsBuildFixture(string installation, string? toolsVersion = null)
    {
        var msbuild = Path.Combine(
            installation,
            "MSBuild",
            "Current",
            "Bin",
            "amd64",
            "MSBuild.exe"
        );
        Directory.CreateDirectory(Path.GetDirectoryName(msbuild)!);
        File.WriteAllText(msbuild, string.Empty);
        if (toolsVersion is not null)
        {
            var tools = Path.Combine(
                installation,
                "MSBuild",
                "Microsoft",
                "VisualStudio",
                toolsVersion,
                "Service Fabric Tools"
            );
            Directory.CreateDirectory(tools);
            File.WriteAllText(
                Path.Combine(tools, "Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.props"),
                string.Empty
            );
            File.WriteAllText(
                Path.Combine(
                    tools,
                    "Microsoft.VisualStudio.Azure.Fabric.ApplicationProject.targets"
                ),
                string.Empty
            );
        }

        return msbuild;
    }

    private static string WriteProject(FabricLiftOfflineScriptHarness harness, string contents)
    {
        var project = Path.Combine(harness.RootDirectory, "Application.sfproj");
        File.WriteAllText(project, contents);
        return project;
    }

    private static bool InvokeRequiresDesktopBuildHost(string project)
    {
        var method = GetProjectType()
            .GetMethod("RequiresDesktopBuildHost", BindingFlags.NonPublic | BindingFlags.Static)!;
        return (bool)method.Invoke(null, [project, null])!;
    }

    private static string InvokeSelectVisualStudioBuildHost(
        string project,
        params (string Path, string Version)[] installations
    )
    {
        var requireDesktop = GetProjectType()
            .GetMethod("RequiresDesktopBuildHost", BindingFlags.NonPublic | BindingFlags.Static)!;
        object?[] arguments = [project, null];
        Assert.IsTrue((bool)requireDesktop.Invoke(null, arguments)!);
        var discovery = JsonSerializer.Serialize(
            installations.Select(i => new
            {
                installationPath = i.Path,
                installationVersion = i.Version,
            })
        );
        var method = GetProjectType()
            .GetMethod(
                "SelectVisualStudioBuildHost",
                BindingFlags.NonPublic | BindingFlags.Static
            )!;
        return (string)method.Invoke(null, [discovery, project, arguments[1]])!;
    }

    private static Type GetProjectType() =>
        typeof(ServiceFabricClusterResource).Assembly.GetType(ProjectTypeName, throwOnError: true)!;
}
