namespace ServiceFabric.Aspire.Hosting;

/// <summary>A native Service Fabric node type and its requested local node count.</summary>
public sealed record ServiceFabricNodeType(string Name, int Count = 1);
