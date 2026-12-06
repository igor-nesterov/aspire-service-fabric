namespace ServiceFabric.Aspire.Hosting;

internal sealed class FabricLiftPreparationFailure(string reason) : Exception(reason);
