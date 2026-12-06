# FabricLift for Aspire

See your local Windows Service Fabric cluster alongside the other resources in
your Aspire dashboard. Inspect node health and find out where Service Fabric
placed each replica of a registered application. Service Fabric still runs your
services; observing a cluster does not change it.

## See your cluster in the dashboard

Start with a .NET 10 AppHost using Aspire 17.0.1, a local cluster running at
`127.0.0.1:19000`, and the Service Fabric management cmdlets available in
Windows PowerShell 5.1. Install the package in the **AppHost project**, not in
each service:

```powershell
dotnet add package ServiceFabric.Aspire.Hosting --prerelease
```

In your AppHost's `Program.cs`, register the cluster with its actual node type
names and counts. This example observes one node of type `Worker`:

```csharp
using Aspire.Hosting;
using ServiceFabric.Aspire.Hosting;

var builder = DistributedApplication.CreateBuilder(args);
builder.AddServiceFabricCluster("fabric", new ServiceFabricNodeType("Worker", 1));
builder.Build().Run();
```

Run `dotnet run`, open the dashboard URL, and select `fabric` or a node to see
its health. You do not need to choose storage directories or deploy an app for
this read-only quickstart.

## Ready to deploy?

Register one or more `.sfproj` projects with `AddServiceFabricProject`, or use
`AddServiceFabricApplication` for a prebuilt directory or `.sfpkg` archive.
Deployment is opt-in: target a known cluster by its manifest hash, or create
a dedicated local development cluster. Service Fabric applies your placement
constraints; the dashboard shows the result.

- [Deploy two projects and choose when to reuse or recreate a cluster](https://github.com/igor-nesterov/aspire-service-fabric#deploy-your-projects)
- [Prepare a dedicated Windows host and its storage directories](https://github.com/igor-nesterov/aspire-service-fabric/blob/main/samples/README.md#prepare-a-dedicated-host)
- [View the sample AppHost](https://github.com/igor-nesterov/aspire-service-fabric/blob/main/samples/FabricLift.AppHost/Program.cs)
