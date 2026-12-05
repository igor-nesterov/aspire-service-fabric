using System.Collections.Immutable;
using Aspire.Hosting.ApplicationModel;

namespace ServiceFabric.Aspire.Hosting;

public sealed class ServiceFabricApplicationResource : Resource
{
    internal ServiceFabricApplicationResource(
        string name,
        string applicationName,
        string packagePath,
        ImmutableDictionary<string, string> parameters
    )
        : base(name)
    {
        ApplicationName = applicationName;
        PackagePath = packagePath;
        Parameters = parameters;
    }

    public string ApplicationName { get; }
    public string PackagePath { get; }
    internal ImmutableDictionary<string, string> Parameters { get; }
}
