using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ServiceFabric.Aspire.Hosting.Tests;

[TestClass]
public sealed class ServiceFabricHostingExtensionsTests
{
    [TestMethod]
    [TestCategory("Portable")]
    public void ClusterDefaultsToObservation()
    {
        var builder = CreateBuilder();

        var cluster = builder.AddServiceFabricCluster("fabric").Resource;

        Assert.AreEqual(ServiceFabricClusterMode.Observe, cluster.Mode);
        Assert.AreEqual("127.0.0.1:19000", cluster.Endpoint);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void LargestSupportedTopologyRegistersAllTwentyFourNodes()
    {
        var builder = CreateBuilder();
        var types = Enumerable
            .Range(1, 8)
            .Select(i => new ServiceFabricNodeType($"Worker{i}", 3))
            .ToArray();

        builder.AddServiceFabricCluster("fabric", types);

        var nodes = builder.Resources.OfType<ServiceFabricNodeResource>().ToArray();
        Assert.AreEqual(24, nodes.Length);
        Assert.AreEqual(24, nodes.Select(node => node.Name).Distinct().Count());
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void LongestDashboardLabelsHaveScopedPoliciesDistinctIconsAndCorrectParents()
    {
        var builder = CreateBuilder();
        var clusterName = "f" + new string('a', 54);
        var types = Enumerable
            .Range(1, 8)
            .Select(i => new ServiceFabricNodeType($"T{i}" + new string('a', 61), 3))
            .ToArray();

        var cluster = builder.AddServiceFabricCluster(clusterName, types).Resource;
        var nodes = builder.Resources.OfType<ServiceFabricNodeResource>().ToArray();

        Assert.AreEqual(24, nodes.Length);
        Assert.AreEqual(24, nodes.Select(node => node.Name).Distinct().Count());
        for (var i = 0; i < nodes.Length; i++)
        {
            var node = nodes[i];
            Assert.AreEqual($"{clusterName}-node-{i + 1} | {node.NodeType}", node.Name);
            Assert.AreSame(
                cluster,
                node.Annotations.OfType<ResourceRelationshipAnnotation>().Single().Resource
            );
            var policy = node.Annotations.OfType<NameValidationPolicyAnnotation>().Single();
            Assert.IsNull(policy.MaxLength);
            Assert.IsFalse(policy.ValidateStartsWithLetter);
            Assert.IsFalse(policy.ValidateAllowedCharacters);
            Assert.IsFalse(policy.ValidateNoConsecutiveHyphens);
            Assert.IsFalse(policy.ValidateNoTrailingHyphen);
        }

        Assert.AreEqual(129, nodes[^1].Name.Length);
        Assert.IsFalse(cluster.Annotations.OfType<NameValidationPolicyAnnotation>().Any());
        var iconsByType = nodes
            .GroupBy(node => node.NodeType, StringComparer.OrdinalIgnoreCase)
            .Select(group =>
            {
                var icons = group
                    .Select(node => node.Annotations.OfType<ResourceIconAnnotation>().Single())
                    .ToArray();
                Assert.AreEqual(
                    1,
                    icons.Select(icon => (icon.IconName, icon.IconVariant)).Distinct().Count()
                );
                return icons[0];
            })
            .ToArray();
        Assert.AreEqual(8, iconsByType.Select(icon => icon.IconName).Distinct().Count());
        foreach (var icon in iconsByType)
        {
            CollectionAssert.Contains(
                new[]
                {
                    "Server",
                    "Database",
                    "Cloud",
                    "Desktop",
                    "Laptop",
                    "Globe",
                    "Cube",
                    "Home",
                },
                icon.IconName
            );
            Assert.AreEqual(IconVariant.Filled, icon.IconVariant);
        }
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DashboardLabelDoesNotRelaxNativeNodeTypeNames()
    {
        var builder = CreateBuilder();

        var exception = Assert.ThrowsExactly<ArgumentException>(() =>
            builder.AddServiceFabricCluster(
                "fabric",
                new ServiceFabricNodeType("Worker | Synthetic", 1)
            )
        );

        Assert.AreEqual("nodeTypes", exception.ParamName);
        Assert.IsFalse(builder.Resources.OfType<ServiceFabricClusterResource>().Any());
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void NativeNodeTypeNameRejectsSixtyFourCharacters()
    {
        var builder = CreateBuilder();

        var exception = Assert.ThrowsExactly<ArgumentException>(() =>
            builder.AddServiceFabricCluster(
                "fabric",
                new ServiceFabricNodeType("n" + new string('a', 63), 1)
            )
        );

        Assert.AreEqual("nodeTypes", exception.ParamName);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void NodeTypeNamesAreUniqueIgnoringCase()
    {
        var builder = CreateBuilder();

        var exception = Assert.ThrowsExactly<ArgumentException>(() =>
            builder.AddServiceFabricCluster("fabric", new("Worker", 1), new("worker", 1))
        );

        Assert.AreEqual("nodeTypes", exception.ParamName);
        Assert.IsFalse(builder.Resources.OfType<ServiceFabricClusterResource>().Any());
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void FourthNodeOfNativeTypeIsRejected()
    {
        var builder = CreateBuilder();

        var exception = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            builder.AddServiceFabricCluster("fabric", new ServiceFabricNodeType("Worker", 4))
        );

        Assert.AreEqual("nodeTypes", exception.ParamName);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void NinthNativeNodeTypeIsRejected()
    {
        var builder = CreateBuilder();
        var types = Enumerable
            .Range(1, 9)
            .Select(i => new ServiceFabricNodeType($"Worker{i}"))
            .ToArray();

        var exception = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            builder.AddServiceFabricCluster("fabric", types)
        );

        Assert.AreEqual("nodeTypes", exception.ParamName);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void SecondClusterCannotClaimFixedGateway()
    {
        var builder = CreateBuilder();
        builder.AddServiceFabricCluster("fabric");

        var exception = Assert.ThrowsExactly<InvalidOperationException>(() =>
            builder.AddServiceFabricCluster("other")
        );

        Assert.AreEqual(
            "Only one Service Fabric cluster can use the local gateway in an AppHost.",
            exception.Message
        );
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void InvalidExistingPinLeavesClusterInObserveMode()
    {
        var cluster = CreateBuilder().AddServiceFabricCluster("fabric");

        var exception = Assert.ThrowsExactly<ArgumentException>(() =>
            cluster.UseExistingCluster("not-a-sha256")
        );

        Assert.AreEqual("manifestSha256", exception.ParamName);
        Assert.AreEqual(ServiceFabricClusterMode.Observe, cluster.Resource.Mode);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void OperatorCannotSwitchFromPinnedExistingToFreshMode()
    {
        var cluster = CreateBuilder()
            .AddServiceFabricCluster("fabric")
            .UseExistingCluster(new string('a', 64));

        Assert.ThrowsExactly<InvalidOperationException>(() =>
            cluster.UseDedicatedCluster(
                @"C:\FabricLift\work",
                @"C:\FabricLift\data",
                @"C:\FabricLift\log"
            )
        );

        Assert.AreEqual(ServiceFabricClusterMode.Existing, cluster.Resource.Mode);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void FreshModeRejectsNestedRootsWithoutChangingMode()
    {
        var cluster = CreateBuilder().AddServiceFabricCluster("fabric");
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var work = Path.Combine(root, "work");

        Assert.ThrowsExactly<ArgumentException>(() =>
            cluster.UseDedicatedCluster(work, Path.Combine(work, "data"), Path.Combine(root, "log"))
        );

        Assert.AreEqual(ServiceFabricClusterMode.Observe, cluster.Resource.Mode);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void ApplicationUsesDeclaredUriWithoutPublishingParameterValues()
    {
        var cluster = CreateBuilder().AddServiceFabricCluster("fabric");
        var application = cluster.AddServiceFabricApplication(
            "guest",
            "fabric:/OriginalName",
            "guest package",
            new Dictionary<string, string>
            {
                ["Placement"] = "NodeType == Worker",
                ["Private"] = "not-dashboard-data",
            }
        );

        Assert.AreEqual("fabric:/OriginalName", application.Resource.ApplicationName);
        var initialState = application
            .Resource.Annotations.OfType<ResourceSnapshotAnnotation>()
            .Single()
            .InitialSnapshot;
        CollectionAssert.DoesNotContain(
            initialState.Properties.Select(property => property.Value?.ToString()).ToArray(),
            "not-dashboard-data"
        );
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void ApplicationCannotNameAnotherFabricAuthority()
    {
        var cluster = CreateBuilder().AddServiceFabricCluster("fabric");

        var exception = Assert.ThrowsExactly<ArgumentException>(() =>
            cluster.AddServiceFabricApplication("guest", "fabric://other/Guest", "package")
        );

        Assert.AreEqual("applicationName", exception.ParamName);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void PackagedLibraryContainsPowerShellEntryPoint()
    {
        var assembly = typeof(ServiceFabricClusterResource).Assembly;

        using var script = assembly.GetManifestResourceStream("FabricLift.Scripts.FabricLift.ps1");

        Assert.IsNotNull(script);
        Assert.IsTrue(script.Length > 0);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void ZeroNodeCountOfNativeTypeIsRejected()
    {
        var builder = CreateBuilder();

        var exception = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            builder.AddServiceFabricCluster("fabric", new ServiceFabricNodeType("Worker", 0))
        );

        Assert.AreEqual("nodeTypes", exception.ParamName);
        Assert.IsFalse(builder.Resources.OfType<ServiceFabricClusterResource>().Any());
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void NullNodeTypeElementIsRejectedWithoutRegisteringCluster()
    {
        var builder = CreateBuilder();

        var exception = Assert.ThrowsExactly<ArgumentException>(() =>
            builder.AddServiceFabricCluster("fabric", [null!])
        );

        Assert.AreEqual("nodeTypes", exception.ParamName);
        Assert.IsFalse(builder.Resources.OfType<ServiceFabricClusterResource>().Any());
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void ClusterResourceNameAcceptsFiftyFiveCharacterBoundary()
    {
        var builder = CreateBuilder();
        var boundaryName = "f" + new string('a', 54);

        var cluster = builder.AddServiceFabricCluster(boundaryName).Resource;

        Assert.AreEqual(boundaryName, cluster.Name);
        Assert.AreEqual(
            $"{boundaryName}-node-1 | Worker",
            builder.Resources.OfType<ServiceFabricNodeResource>().Single().Name
        );
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void ClusterResourceNameRejectsFiftySixCharacters()
    {
        var builder = CreateBuilder();
        var oversizedName = "f" + new string('a', 55);

        var exception = Assert.ThrowsExactly<ArgumentException>(() =>
            builder.AddServiceFabricCluster(oversizedName)
        );

        Assert.AreEqual("name", exception.ParamName);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void ClusterResourceNameRejectsTrailingDash()
    {
        var builder = CreateBuilder();

        var exception = Assert.ThrowsExactly<ArgumentException>(() =>
            builder.AddServiceFabricCluster("fabric-")
        );

        Assert.AreEqual("name", exception.ParamName);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void GeneratedNodeResourceCollisionLeavesBuilderUnchanged()
    {
        var builder = CreateBuilder();
        var collision = new CustomTestResource("fabric-node-1 | Worker");
        collision.Annotations.Add(NameValidationPolicyAnnotation.None);
        builder.AddResource(collision);

        var exception = Assert.ThrowsExactly<ArgumentException>(() =>
            builder.AddServiceFabricCluster("fabric")
        );

        Assert.AreEqual("name", exception.ParamName);
        Assert.IsFalse(builder.Resources.OfType<ServiceFabricClusterResource>().Any());
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void SiblingPrefixedRootsAreAcceptedWhileDriveAndUncRootsAreRejected()
    {
        var root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var cluster = CreateBuilder().AddServiceFabricCluster("fabric");

        var driveRootError = Assert.ThrowsExactly<ArgumentException>(() =>
            cluster.GenerateConfigurationBundle(
                Path.GetPathRoot(root)!,
                Path.Combine(root, "data"),
                Path.Combine(root, "log")
            )
        );
        var uncRootError = Assert.ThrowsExactly<ArgumentException>(() =>
            cluster.GenerateConfigurationBundle(
                @"\\localhost\share\work",
                Path.Combine(root, "data"),
                Path.Combine(root, "log")
            )
        );
        cluster.GenerateConfigurationBundle(
            Path.Combine(root, "work"),
            Path.Combine(root, "work-data"),
            Path.Combine(root, "work-log")
        );

        Assert.AreEqual("workRoot", driveRootError.ParamName);
        Assert.AreEqual("workRoot", uncRootError.ParamName);
        Assert.AreEqual(ServiceFabricClusterMode.Bundle, cluster.Resource.Mode);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DuplicateApplicationUriIgnoringCaseIsRejected()
    {
        var cluster = CreateBuilder().AddServiceFabricCluster("fabric");
        cluster.AddServiceFabricApplication("guest-one", "fabric:/GuestApp", "pkg-one");

        var exception = Assert.ThrowsExactly<ArgumentException>(() =>
            cluster.AddServiceFabricApplication("guest-two", "fabric:/guestapp", "pkg-two")
        );

        Assert.AreEqual("applicationName", exception.ParamName);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void DuplicateApplicationParameterIgnoringCaseIsRejected()
    {
        var cluster = CreateBuilder().AddServiceFabricCluster("fabric");
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GuestPlacement"] = "NodeTypeName == Worker",
            ["guestplacement"] = "NodeTypeName == Other",
        };

        var exception = Assert.ThrowsExactly<ArgumentException>(() =>
            cluster.AddServiceFabricApplication("guest", "fabric:/GuestApp", "pkg", parameters)
        );

        Assert.AreEqual("parameters", exception.ParamName);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void PublishModeDoesNotRegisterBackgroundWorker()
    {
        var builder = DistributedApplication.CreateBuilder(
            new DistributedApplicationOptions
            {
                Args = ["--publisher", "manifest"],
                DisableDashboard = true,
            }
        );

        var cluster = builder.AddServiceFabricCluster("fabric");
        var application = cluster.AddServiceFabricApplication("guest", "fabric:/Guest", "pkg");

        Assert.IsTrue(
            cluster.Resource.Annotations.OfType<ManifestPublishingCallbackAnnotation>().Any()
        );
        Assert.AreSame(
            cluster.Resource,
            application
                .Resource.Annotations.OfType<ResourceRelationshipAnnotation>()
                .Single()
                .Resource
        );
        Assert.AreEqual(
            0,
            builder.Services.Count(descriptor =>
                descriptor.ServiceType == typeof(IHostedService)
                && descriptor.ImplementationFactory?.Method.DeclaringType?.Assembly
                    == typeof(ServiceFabricClusterResource).Assembly
            )
        );
    }

    private static IDistributedApplicationBuilder CreateBuilder() =>
        DistributedApplication.CreateBuilder(
            new DistributedApplicationOptions { DisableDashboard = true }
        );

    private sealed class CustomTestResource(string name) : Resource(name);
}
