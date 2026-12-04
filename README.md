# FabricLift

**Service Fabric, meet your Aspire inner loop.**

[![Stage: design preview](https://img.shields.io/badge/stage-design_preview-orange)](#project-status)
[![Target: Windows](https://img.shields.io/badge/target-Windows-blue)](#limitations)
[![License: MIT](https://img.shields.io/badge/license-MIT-green)](LICENSE)

FabricLift is a planned Aspire hosting integration for running Service Fabric applications on a local Windows development cluster.

The goal: describe a small cluster in your AppHost, bring it to a healthy state, and run existing Service Fabric applications alongside the rest of your Aspire environment.

> **Not an installable extension yet.** This repository currently contains documentation and a license only. No NuGet package, implementation, sample AppHost, or build/publish workflow has shipped.

## Why FabricLift?

Service Fabric applications do not stop being useful when your development workflow moves to Aspire. But starting a cluster, matching its configuration, deploying packages, and checking readiness are separate steps today.

FabricLift aims to connect those steps:

- **One development entry point:** declare the local cluster in an AppHost.
- **Small, configurable topology:** request 1-7 logical nodes for local development.
- **Honest readiness:** wait for cluster and system-service health, not just a running Windows service.
- **Keep Service Fabric in charge:** Service Fabric still manages replicas, placement, and application activation.

This is a development integration, not a replacement for Service Fabric or a production cluster deployment tool.

## Project status

| Item | Status |
| --- | --- |
| Project name | **FabricLift** |
| Repository | `igor-nesterov/aspire-service-fabric` |
| Planned NuGet package | `ServiceFabric.Aspire.Hosting` |
| Planned first release | `0.1.0-alpha.1` |
| Initial Aspire dependency candidate | `13.2.2`, found in the development machine's local NuGet cache |
| Current deliverable | README and MIT license |

Aspire SDK/framework compatibility has not been build-tested for this project. Package naming and the proposed API remain subject to implementation and NuGet namespace availability.

## Intended workflow

```text
AppHost settings
    |
    v
Check prerequisites and existing cluster
    |
    +-- Matching topology --> Reuse, or start if stopped
    |
    +-- Missing/different --> Generate and validate configuration
                                  |
                                  v
                         Approve privileged setup
                         and any destructive reset
                                  |
                                  v
                         Provision and start cluster
    |
    v
Verify expected nodes and system-service health
    |
    v
Deploy application packages and verify service readiness
```

These are planned behaviors, not features available today:

1. Validate the requested node count, installed runtime, permissions, endpoints, and cluster ownership.
2. Generate a consistent configuration bundle before changing a running cluster.
3. Reuse a matching cluster. Application-only changes must not trigger cluster recreation.
4. Require explicit approval before replacing a cluster and potentially losing application state.
5. Use an elevated provisioning process where required; do not require the entire AppHost to run as administrator.
6. Report readiness only after the expected nodes and required system services are healthy.
7. Leave the cluster and its data intact when AppHost exits by default.

## What the experiments established

Manual experiments on one Windows workstation with approximately 32 GB RAM established:

| Experiment | Observed result |
| --- | --- |
| Custom standalone manifest with 10 logical nodes | All ten nodes reached `Up` and reported `Ok`; cluster health was observed as `Ok`. |
| Custom cluster with `Stateful`, `Worker`, and `Gateway` native node types | One node of each type reached `Up` / `Ok`. Overall cluster and Upgrade Orchestration Service health passed three consecutive checks after bootstrap metadata was supplied. |
| Seven nodes arranged as five `Stateful`, one `Worker`, and one `Gateway`, all on one IP | Manifest validation passed, but endpoint inspection exposed port collisions among the five `Stateful` nodes. This layout was **not deployed**. |

The tested machine used Service Fabric runtime **11.3.365.1** and SDK **8.3.365.1**. These observations are not a compatibility certification, automated test suite, or guarantee for other machines.

No application workload, five-replica stateful service, production placement policy, or cross-machine failover was validated. The name `Stateful` identifies a node type; it does not mean a stateful application was deployed.

### Why the complete bootstrap matters

Calling `New-ServiceFabricNodeConfiguration` created the nodes but did not supply every artifact expected by standalone cluster services.

The Upgrade Orchestration Service initially crashed because it lacked:

- `ClusterConfigMetadata.json`: the serialized baseline cluster resource.
- `ClusterConfig.json`: the original configuration used by its backup mechanism.

Supplying the matching artifacts restored health. The experimental repair used a private DeploymentManager method through reflection. That is version-sensitive and **not a supported, stable API contract** for a reusable package.

The implementation must use the complete supported provisioning path where possible. Any unavoidable internal dependency needs explicit version gating, documented limitations, and repeatable tests. Manifest validation alone is not enough.

## Limitations

| Boundary | What it means |
| --- | --- |
| **Windows-only initial scope** | Linux, macOS, WSL, and containerized cluster provisioning are not planned for the first alpha. |
| **Service Fabric must already be installed** | A NuGet package does not replace the Service Fabric runtime or grant administrator privileges. |
| **1-7 total local nodes, planned** | This is a project policy, not a Service Fabric limit or memory guarantee. Every node count in this range still needs validation. |
| **Logical nodes share one machine** | They share RAM, CPU, disk, and host failures. They do not reproduce production high availability. |
| **Native node types own endpoint settings** | Multiple nodes sharing one native type and the same IP can collide on ports. Only one node per native type has been demonstrated successfully here. |
| **Production placement may not fit locally** | Five replicas constrained to one node type need five eligible nodes. Additional nodes of other types do not satisfy that requirement. |
| **Placement-role mapping is unproven** | Giving nodes distinct native types plus a shared placement property is a possible later approach, not equivalent to preserving a production `NodeType` constraint. |
| **Cluster replacement can destroy state** | Applications and persisted data may be lost. Reset must never happen silently. |
| **Provisioning is machine-wide** | The Windows Service Fabric host service is shared infrastructure, not an isolated resource per AppHost. Concurrent ownership must be controlled. |
| **UAC is a real boundary** | Some setup operations require elevation. Unattended use requires separately arranged administrative authorization. |
| **Version compatibility is unverified beyond experiments** | Internal provisioning behavior can change across Service Fabric releases. Unknown versions must not be assumed compatible. |
| **Local, unsecured development only** | Experiments used loopback addresses and no cluster authentication. They are not a basis for exposing management endpoints to a network. |
| **No production or Azure cluster management** | Production lifecycle, remote cluster administration, and faithful reproduction of production node-type capacity are out of scope. |

The SDK's local development presets accept one or five nodes. The ten-node experiment used the separate standalone configuration path; it did not add a new preset to Local Cluster Manager.

## First-alpha roadmap

- [x] Establish project name, scope, and documented limitations.
- [ ] Implement version-aware local provisioning and complete bootstrap artifacts.
- [ ] Add an Aspire resource with configurable node count and meaningful readiness.
- [ ] Add a small AppHost sample and application deployment smoke test.
- [ ] Test reuse, recreation, reboot, denied elevation, endpoint conflicts, and interrupted setup on disposable Windows machines.
- [ ] Build, test, and pack through GitHub Actions.
- [ ] Publish approved releases to NuGet.org using trusted publishing.

**Implementation starts only after review of this initial repository.** There is no release tag or automatic publication in this first step.

NuGet trusted publishing will require a publisher policy configured by the NuGet package owner. GitHub authentication alone does not authorize publishing to NuGet.org.

## Background reading

- [Aspire custom resources](https://aspire.dev/extensibility/custom-resources/)
- [Community Toolkit for Aspire](https://github.com/CommunityToolkit/Aspire)
- [Service Fabric standalone cluster setup](https://learn.microsoft.com/en-us/azure/service-fabric/service-fabric-cluster-creation-for-windows-server)
- [Service Fabric application deployment lifecycle](https://learn.microsoft.com/en-us/azure/service-fabric/service-fabric-deploy-remove-applications)
- [Service placement constraints](https://learn.microsoft.com/en-us/azure/service-fabric/service-fabric-cluster-resource-manager-configure-services)

FabricLift is an independent project, not an official Microsoft or Community Toolkit integration.

## License

[MIT](LICENSE) - Copyright (c) 2026 Igor Nesterov.
