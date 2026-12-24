# Proposed canonical amendments

Base daee3f5a. These are proposed insertions. Recheck identifier availability and the [source map](../../../../docs/normative-source-map.md) on adoption. Keep both canonical trees and executable baselines unchanged during proposal review.

| Canonical OpenSpec addition | Numbered owners | Acceptance |
|---|---|---|
| [Durable workflow termination is passively observable](../specs/management-and-querying/spec.md) | MG-085, extending observation under MG-003 | AC-699, AC-700 |
| [Handle contract](../specs/developer-facing-surface/spec.md) | PR-091 and the two document 17 declarations | AC-699, AC-700 |

Append each linked requirement with all its scenarios verbatim under Requirements in the matching canonical OpenSpec capability. Preserve existing requirements. Apply the following text to the numbered owners in the same adoption checkpoint.

## [09 Management operations](../../../../docs/specs/09-requirements-management-operations.md)

Append after MG-084.

### MG-085 Passive Durable terminal observation

`WaitForTerminalAsync` SHALL observe only its bound Durable instance and return the detached `WorkflowInstanceSnapshot` of an authoritative committed terminal observation, preserving instance and definition identity, outcome and failure as in `GetSnapshotAsync`. Completed, Failed, TimedOut, Cancelled and Terminated are terminal. Pending, Running, Waiting and CancellationRequested are nonterminal. The observer SHALL NOT drive execution, acquire authority, issue control commands, acknowledge deliveries, extend retention, require typed output decoding or wait for physical cleanup. A start can return before registration. A request acknowledgement does not guarantee terminality. An inline rejection retains its existing exception behavior. A rejection committed by a later worker is observable in the failed snapshot.

Subscribe before the first authoritative read, including for a previously terminal instance. Serialize reads per waiter. After each completed nonterminal read schedule the next authoritative read within one second subject to scheduler and provider availability. Matching local hints may wake it earlier. Coalesce signals without catch-up bursts. Hints never establish state. Cover commits before subscription, during a read and between reading and suspension, including remote commits with no local hint.

Caller cancellation, observing host stop or owning service provider disposal SHALL cancel the affected observation, signal its in-flight read and prevent further reads. Check cancellation before reading and again before selecting the returned snapshot. Cancellation observed then wins. Later cancellation cannot revoke a selected result. Preserve the caller token for caller cancellation. Caller cancellation SHALL NOT cancel the workflow or another observer. Release subscriptions, timers and linked cancellation resources on every exit once the outstanding read returns. A provider that delays cancellation may delay return. Missing projection SHALL raise `WorkflowInstanceNotFoundException` on any probe. Propagate other query failures without implicit retries.

## [10 Provider model](../../../../docs/specs/10-provider-model-and-extensibility.md)

Append after PR-090.

### PR-091 Durable terminal snapshot wait

`WorkflowInstanceHandle` SHALL expose the public nonvirtual member specified in document 17. Resultful handles inherit it. Durable handles support it on initial start, replay and reopening under the existing binding rules, with or without output. A pre-cancelled token SHALL cause cancellation with that token before mode dispatch, subscription or reading. With a live token an Ephemeral handle SHALL reject this wait with `NotSupportedException` even after retirement. Durable handles retain the existing rejection of `WaitForSettlementAsync`. Keep output, Ephemeral settlement and DAG notification contracts unchanged. All Durable providers SHALL support MG-085 without requiring local execution or peer notifications.

## [17 Mode matrix](../../../../docs/specs/17-selected-mode-capability-matrix.md)

In the base `WorkflowInstanceHandle` declaration immediately after `GetSnapshotAsync`, insert the following member. Keep the existing snapshot shape and derived declaration.

```csharp
    public ValueTask<WorkflowInstanceSnapshot> WaitForTerminalAsync(
        CancellationToken cancellationToken = default);
```

After the enclosing code fence insert this paragraph.

> Both Durable handle forms support `WaitForTerminalAsync` under MG-085 and PR-091. It returns the committed final snapshot even for unsuccessful outcomes. It does not guarantee observation of any intermediate registration, output availability or physical settlement. Ephemeral handles support their existing settlement wait and reject terminal observation under PR-091.

## [17 Authoring companion](../../../../docs/specs/17-public-authoring-contract.cs)

In the final `WorkflowInstanceHandle` member fragment immediately after `WaitForSettlementAsync`, insert the declaration below. The return type is the existing document 17 record. Update the introductory comment on the fragment to read `// Additions include ExceptionType, WaitForSettlementAsync and WaitForTerminalAsync.`

```csharp
    public ValueTask<WorkflowInstanceSnapshot> WaitForTerminalAsync(
        CancellationToken cancellationToken = default) => throw new NotSupportedException();
```

## [12 Acceptance criteria](../../../../docs/specs/12-acceptance-criteria.md)

Append after AC-698.

- **AC-699** Verify the exact inherited method, pre-cancellation and unsupported modes. Cover resultful and resultless Durable starts, replay and reopened handles, every nonterminal and terminal status, original binding, failure and outcome, and terminal observation without output decoding. Force both creating and worker visits, delayed registration, inline rejection, later committed failure and cancellation acknowledgement before finalization. Verify unchanged output, Ephemeral settlement and DAG wait behavior.
- **AC-700** Exercise local and silent remote completion, cold restart, lost, duplicated, stale and concurrent hints, and the subscription and suspension races. Measure serialized reads and the one-second rescheduling bound with a controlled clock. Check missing projections, read faults, isolated cancellation, host stop, disposal, delayed provider cancellation and cleanup on every exit. Verify observation performs no workflow writes and never acquires execution authority. Include InMemory and real PostgreSQL and SQL Server against their supported configurations.

## Unchanged scope

No change to execution authority, persistence schema, worker capability selection, timeout policy, retention or cleanup duties. Existing management and observability surfaces require no new metric or public host option. Document 12 supplies acceptance evidence for the two additions. It introduces no third OpenSpec capability. Refresh executable signatures only alongside implementation and record provenance separately for pending and adopted requirements.
