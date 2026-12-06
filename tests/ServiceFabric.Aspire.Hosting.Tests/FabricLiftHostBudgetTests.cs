using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace ServiceFabric.Aspire.Hosting.Tests;

[TestClass]
public sealed class FabricLiftHostBudgetTests
{
    private const string Pin = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string ReceiptId = "0123456789abcdef0123456789abcdef";

    [TestMethod]
    public void FreshBudgetIncludesBuildStartAndReadiness()
    {
        var budget = Estimate("fresh", recreate: false);

        Assert.AreEqual(TimeSpan.FromMinutes(27), budget);
    }

    [TestMethod]
    public void RecreateBudgetAlsoIncludesNativeStopAndRetirementWaits()
    {
        var budget = Estimate("fresh", recreate: true);

        Assert.AreEqual(TimeSpan.FromMinutes(34), budget);
    }

    [TestMethod]
    public void ObserveBudgetRemainsThirtySeconds()
    {
        var budget = Estimate("observe", recreate: true);

        Assert.AreEqual(TimeSpan.FromSeconds(30), budget);
    }

    [TestMethod]
    [TestCategory("Portable")]
    public void ValidateBudgetUsesTwoMinuteBound()
    {
        Assert.AreEqual(TimeSpan.FromMinutes(2), Estimate("validate", recreate: false));
        Assert.AreEqual(TimeSpan.FromMinutes(2), Estimate("validate", recreate: true));
    }

    [TestMethod]
    public void OtherOperationsKeepStandardBuildBudget()
    {
        var budget = Estimate("deploy", recreate: false);

        Assert.AreEqual(TimeSpan.FromMinutes(15), budget);
    }

    [TestMethod]
    public void FreshReceiptAcceptsManifestAndNonEmptyGeneration()
    {
        Assert.IsTrue(IsFreshReceipt(Pin, ReceiptId));
    }

    [TestMethod]
    public void FreshReceiptRejectsMalformedManifest()
    {
        Assert.IsFalse(IsFreshReceipt(Pin[..^1], ReceiptId));
    }

    [TestMethod]
    public void FreshReceiptRejectsEmptyGeneration()
    {
        Assert.IsFalse(IsFreshReceipt(Pin, "00000000000000000000000000000000"));
    }

    private static TimeSpan Estimate(string operation, bool recreate) =>
        (TimeSpan)Invoke(
            "ServiceFabric.Aspire.Hosting.FabricLiftHostBudget",
            "Estimate",
            operation,
            recreate
        );

    private static bool IsFreshReceipt(string pin, string generationId) =>
        (bool)Invoke(
            "ServiceFabric.Aspire.Hosting.FabricLiftProtocol",
            "IsFreshReceipt",
            pin,
            generationId
        );

    private static object Invoke(string typeName, string methodName, params object[] arguments)
    {
        var type =
            typeof(ServiceFabricClusterResource).Assembly.GetType(typeName, throwOnError: true)
            ?? throw new InvalidOperationException($"Missing type {typeName}.");
        var method =
            type.GetMethod(methodName, BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException($"Missing method {typeName}.{methodName}.");
        return method.Invoke(null, arguments)
            ?? throw new InvalidOperationException(
                $"Method {typeName}.{methodName} returned null."
            );
    }
}
