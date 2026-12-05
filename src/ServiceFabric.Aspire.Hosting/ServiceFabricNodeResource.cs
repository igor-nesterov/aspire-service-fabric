using Aspire.Hosting.ApplicationModel;

namespace ServiceFabric.Aspire.Hosting;

public sealed class ServiceFabricNodeResource : Resource
{
    internal ServiceFabricNodeResource(string name, string nodeType, int slot)
        : base(name)
    {
        NodeType = nodeType;
        Slot = slot;
    }

    public string NodeType { get; }
    public int Slot { get; }
}
