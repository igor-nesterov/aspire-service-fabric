using Aspire.Hosting.ApplicationModel;

namespace ServiceFabric.Aspire.Hosting;

public sealed class ServiceFabricNodeResource : Resource
{
    internal ServiceFabricNodeResource(
        string name,
        string nodeType,
        int slot,
        string iconName,
        IconVariant iconVariant
    )
        : base(name)
    {
        NodeType = nodeType;
        Slot = slot;
        IconName = iconName;
        IconVariant = iconVariant;
        Annotations.Add(NameValidationPolicyAnnotation.None);
        Annotations.Add(new ResourceIconAnnotation(iconName, iconVariant));
    }

    public string NodeType { get; }
    public int Slot { get; }
    internal string IconName { get; }
    internal IconVariant IconVariant { get; }
}
