# Task 9.4 typed DAG and fenced Kubernetes companion journeys

The [typed DAG sample](../../../../samples/OrcaCore.Examples/DagExample.cs)
registers the durable node workflow and DAG host explicitly. Its second node
maps the first node's typed `OutputOf` value. The registration and start use
`GetHandleOrThrow()`, and `WaitForTerminalAsync` waits through the public
notification path. The sample asserts a successful dependent output of 42.
It uses the in-memory provider in Development and keeps data for this process.
The existing no-argument ephemeral sample still returns 42.

```powershell
dotnet run --project samples/OrcaCore.Examples -- --dag
```

The outward-only [Kubernetes companion](../../../../eng/qualification/KubernetesCompanion/Program.cs)
uses public durable workflow, typed event and lease-recovery APIs. Its
post-wait step stays inside the protection scope and validates the typed
report, Job UID, operation identity, protection token and terminality before
release. The [real-cluster qualification](../../../../eng/qualification/KubernetesCompanion/README.md)
covers stale UID, nonterminal reports, worker replacement, quarantine,
trusted stop and successor completion on Docker Desktop with PostgreSQL.
The [package consumer](../../../../tests/OrcaCore.DeveloperSurface.Guards/PackageFixtures/KubernetesCompanion/Program.cs)
also exercises the terminal report shape and trusted stop through the public
candidate packages. EKS authentication and discovery have a separate
deployment qualification scope.
