# Candidate package qualification on Kubernetes

The [companion application](../../../samples/OrcaCore.KubernetesCompanion/) is an executable
project in `OrcaCore.slnx`. It uses the public durable workflow and event-ingress APIs with
PostgreSQL and Kubernetes `batch/v1` Jobs. The qualification runner builds the same sources
outside the repository with a fresh NuGet cache and checks the restored OrcaCore package
bytes against the candidate feed.

Use PowerShell 7, the repository's .NET SDK, `kubectl`, a disposable PostgreSQL database, and a
Kubernetes context that can create and remove disposable namespaces and manage Jobs and Pods.
Kubernetes 1.31 and later provide terminal Job conditions after the controller finishes terminating
the Pods. Configure the database connection in `ORCA_COMPANION_POSTGRES` before running.

```powershell
./eng/Pack-Packages.ps1 -Version 0.1.0-companion.local.1 -OutputDirectory artifacts/companion
./eng/Test-KubernetesCompanion.ps1 -Version 0.1.0-companion.local.1 -PackageDirectory artifacts/companion -Context docker-desktop
```

The runner creates a namespace and PostgreSQL schema for each report case. Its namespace cleanup
request carries the original UID as a Kubernetes precondition. The database owner can dispose of
the test database after the run.

For each case the probe exercises the following behavior.

1. Submit a real Job while holding one durable resource ticket. Repeating the operation with the
   same manifest observes the original UID. Changing the manifest for that operation fails.
2. Observe a running Pod and a committed callback wait, stop the worker process, and open the
   original workflow on a fresh worker. Starting with the same key finds the original instance.
3. Send a stale-UID or nonterminal report through a definition-less callback service. Observe that
   the original lease remains held and the successor stays queued. Cancel the original owner and
   verify that the same ticket enters quarantine.
4. Reject a stop request with a stale UID. Request stop for the original UID and keep capacity
   reserved through the request acknowledgement. Wait for a terminal Job condition and confirm
   that the Pods owned by that UID or labelled with that protection token have stopped.
5. Confirm stop through the trusted lease-recovery API and replay the confirmation. Start a fresh
   worker so the hosted recovery path adopts the promoted successor. Verify the distinct operation,
   protection token, Job UID and ticket.
6. Watch the successor Job reach completion with `kubectl wait`. Independently relist its terminal
   condition and redeliver the same normalized event. Confirm ingress deduplication and typed output.

The invalid-report branch uses a delay longer than the workflow's entire allowed lifetime.
Cancellation or the workflow deadline therefore settles the owner through the quarantine path.
The simulator also sends a second invalid report to verify that it cannot advance that branch.

Local qualification ran both cases on Docker Desktop Kubernetes 1.36.1 with PostgreSQL 16
and candidate packages built from `26c22660`. EKS identity and discovery, a lost create
response, and the full Section 8 acceptance catalog have separate qualification scope.
