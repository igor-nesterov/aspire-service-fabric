namespace ServiceFabric.Aspire.Hosting;

internal sealed class FabricLiftLifecycleRefusal(string message)
    : InvalidOperationException(message);
