using System.Collections.Immutable;
using Aspire.Hosting.ApplicationModel;

namespace ServiceFabric.Aspire.Hosting;

public sealed class ServiceFabricApplicationResource : Resource
{
    internal ServiceFabricApplicationResource(
        string name,
        string applicationName,
        ApplicationSource source,
        ImmutableDictionary<string, string> parameters
    )
        : base(name)
    {
        ApplicationName = applicationName;
        Source = source;
        Parameters = parameters;
    }

    public string ApplicationName { get; }

    /// <summary>Original package path for a prebuilt application.</summary>
    /// <exception cref="InvalidOperationException">The application is project-backed; see <see cref="ProjectPath"/>.</exception>
    public string PackagePath =>
        Source is PrebuiltPackage package
            ? package.Path
            : throw new InvalidOperationException(
                "Project-backed applications do not have a prebuilt package path."
            );

    /// <summary>Absolute source path for a project-backed application; null for a prebuilt package.</summary>
    public string? ProjectPath => (Source as Project)?.Path;

    /// <summary>Packaging configuration for a project-backed application.</summary>
    public string? Configuration => (Source as Project)?.Configuration;
    internal ApplicationSource Source { get; }
    internal ImmutableDictionary<string, string> Parameters { get; }

    internal abstract record ApplicationSource(string Path);

    internal sealed record PrebuiltPackage(string Path) : ApplicationSource(Path);

    internal sealed record Project(string Path, string Configuration) : ApplicationSource(Path);
}
