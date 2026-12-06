# OrcaCore 0.1.0-preview.4

OrcaCore is a pre-production .NET 10 workflow engine. APIs and persistence formats
can change between previews. This release uses source commit
[97dcd79e](https://github.com/dekrevedko/Workflow-orca/commit/97dcd79ef070f47d37ee8697458a3f59a7706772).

## Changes since preview.3

- Typed DAG handles support start, reopen, wait, and cancellation. The release
  exercises dependency admission, child lineage, mixed outbox dispatch, and restart
  on PostgreSQL and experimental SQL Server.
- Durable workflow output waits observe remote completion through a bounded recheck
  alongside local wakeups. Checkpoint changes advance the stream version to fence
  competing hosts. A state query before the first committed checkpoint raises
  `WorkflowStateUnavailableException`.
- The shared value codec rejects state and input that lose data when copied or
  persisted. Durable initialization failure reaches a terminal state. A previously
  stored value that fails the new codec checks may need attention before replay.
- Resource governance recovers from the latest committed full state. Increasing
  capacity grants the eligible FIFO prefix atomically. A live FIFO head can still
  block younger requests.
- Ephemeral deadline election fences late results. Retention uses an eligibility
  index, and supported ephemeral workflows run through the compiled plan.
- The in-memory durable provider is for development and testing. Hosts using it
  outside those environments receive a startup warning.

[Upgrade behavior and compatibility details](https://github.com/dekrevedko/Workflow-orca/blob/97dcd79ef070f47d37ee8697458a3f59a7706772/docs/prerelease-notes.md)

## Support scope

PostgreSQL is the v1 production storage target. SQL Server remains experimental.
Its ordinary workflow and resource governance storage use shared documents.

Native qualification covers the bounded public ephemeral recipe on Windows Server
2025 and Ubuntu 24.04 x64. The Kubernetes companion has local cluster evidence.
EKS identity and deployment have their own qualification scope.

## Install on .NET 10

```powershell
dotnet add YourProject.csproj package OrcaCore.Engine.Ephemeral --version 0.1.0-preview.4
```

Use the same version throughout the package closure.
[Durable provider roles](https://github.com/dekrevedko/Workflow-orca/blob/97dcd79ef070f47d37ee8697458a3f59a7706772/docs/production-readiness.md#durable-storage-support) ·
[Native recipe and limits](https://github.com/dekrevedko/Workflow-orca/blob/97dcd79ef070f47d37ee8697458a3f59a7706772/docs/ephemeral-native-support.md)
