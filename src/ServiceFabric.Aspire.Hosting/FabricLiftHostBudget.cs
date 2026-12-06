namespace ServiceFabric.Aspire.Hosting;

internal static class FabricLiftHostBudget
{
    private static readonly TimeSpan Observe = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Build = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan NativeStop = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RetirementWaits = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan NativeStart = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Readiness = TimeSpan.FromMinutes(10);

    internal static TimeSpan Estimate(string operation, bool recreate) =>
        operation switch
        {
            "observe" => Observe,
            "validate" => TimeSpan.FromMinutes(2),
            "fresh" => Build
                + NativeStart
                + Readiness
                + (recreate ? NativeStop + RetirementWaits : TimeSpan.Zero),
            _ => Build,
        };
}
