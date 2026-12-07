namespace ServiceFabric.Aspire.Hosting;

/// <summary>Controls how a dedicated Service Fabric AppHost obtains administrator rights.</summary>
public enum ServiceFabricElevationMode
{
    /// <summary>Require the operator to start the AppHost as Administrator. Never prompt.</summary>
    RequireElevatedAppHost = 0,

    /// <summary>Allow an eligible standalone AppHost EXE to request Windows elevation for itself.</summary>
    PromptForAppHost = 2,
}
