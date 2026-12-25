# Design

## Context

A Durable start commits the instance and its continuation before the foreground drive tries to take authority. A busy drive can return without advancing. A cancellation command can commit a request and then lose the race to finalize it. Both behaviors preserve a single writer. The [start path](../../../src/OrcaCore.Engine.Durable/Execution/DurableWorkflowRuntime.cs#L199-L237) only propagates a rejection observed during that creating visit. Durable status is a snapshot of committed facts.

Controlled probes on daee3f5a held the next visit in either the caller or the hosted worker. Each ordering ran three times per scenario. In 12 worker-first runs the initial observation differed from what the tests expected. All 24 reached the expected durable outcome after continuing. This establishes a sufficient explanation. The original hosted failures lack owner traces.

| Trigger | Caller first | Worker first | Required evidence in either order |
|---|---|---|---|
| Oversized checkpoint after restart | Cancelled | CancellationRequested | Exactly one cancellation request and terminal cancellation, unchanged step counts |
| Duplicate protected wait without retry | Inline exception | Handle then failure | One registered wait, named ambiguity failure, both pools free |
| Correlated event accepted before start | Completed | Running | Applied inbox bound to the instance, correct checkpoint and completed workflow |
| First host starts a cold wait | Registration present | No registration yet | One specific active registration before competing deliveries, one match and output 42 |

## Goals / Non-Goals

Give callers one way to observe final Durable status, including resultless workflows and unsuccessful outcomes. Keep the meaning of existing operations intact. No new workflow command, execution permit, cross-host callback, retention pin, event stream, state deserialization contract or guarantee of physical resource release.

## Decisions

### One member with a stable stopping condition

Add the [handle member](specs/developer-facing-surface/spec.md) to the existing base. Return the same immutable metadata shape as GetSnapshotAsync. Use it through either a typed or untyped handle obtained at start or by the current definition's GetInstanceAsync. A typed caller can still ask separately for business output. The caller chooses a deadline with a CancellationToken. Absent cancellation, a parked workflow can remain pending indefinitely.

Do not promise that every transient status will be seen. A general WaitForStatusAsync can miss Waiting entirely or match an unrelated registration. Predicates would run application code in the observer and complicate failures and retries. Keep a bounded test helper for exact, stable wait registrations. Defer a production readiness API until its identity and missed-transition semantics have a separate contract.

### Bind to the existing Durable observation path

Wire a terminal wait delegate through the internal base and typed handle constructors and [Durable adapter](../../../src/OrcaCore.Engine.Durable/DurableApplicationContractFactory.cs). Both handle factories must retain the original InstanceBinding. Existing Ephemeral factories provide no Durable delegate. Pre-cancellation wins before mode dispatch, consistent with WaitForSettlementAsync. A live token on an Ephemeral handle yields NotSupportedException even after retirement.

Reuse the local commit source, stopping token, TimeProvider and one-second upper bound from [Durable output waiting](../../../src/OrcaCore.Engine.Durable/Facade/DurableWorkflowFacade.cs#L738-L795). Keep output translation separate. A pending probe needs only authoritative projection metadata. On observing a terminal projection build the same detached snapshot, binding and failure as GetSnapshotAsync from that observation. Avoid repeated history, checkpoint or output reads for pending instances. Never deserialize a typed output to decide terminality. Missing required metadata is a query failure. Preserve existing snapshot consistency and retention behavior. Do not turn a missing projection into a successful terminal result.

1. Check caller cancellation and mode, then link observation to host stopping and provider disposal. Subscribe for this instance before reading. Hints carry no authority.
2. Check the linked token, run one authoritative probe, then check cancellation before selecting the result. Return the terminal snapshot for any of the five terminal statuses. A result already selected stands. Surface provider failures directly. For cancellation of the linked read preserve the caller token when it was cancelled.
3. After a pending probe, arm one one-shot recheck within one second of read completion. A matching hint, including one during the read, may satisfy the current signal earlier. Coalesce duplicate hints. Replace the signal before the next read so a late signal against the old one is covered by that read. No overlapping read, catch-up queue or background polling after return.
4. On cancellation, stop scheduling and signal the in-flight read. On all exits dispose the timer and linked source and unsubscribe even if a query failed. A provider ignoring cancellation can delay return. Disposing or cancelling one observer has no effect on peers or workflow control.

### Test changes before adoption

Use existing APIs in the four repairs. Bound observation by each test's deadline and fail on an unexpected terminal state. Never replace a cardinality assertion with a permissive retry. Separate the no-retry inline duplicate rejection from the worker-owned path. For the first, withhold background pumps until foreground admission completes. For the second, arrange a real retry boundary or an explicit worker handoff and check the persisted error, terminal history, replay and resource disposition. Keep the uncertain branch's quarantine and confirmation coverage. No sleeps as proof of progress.

## Risks / Trade-offs

- A waiter contributes one serialized read stream. Many simultaneous waits can amplify database work. Measure idle reads, burst hints, outstanding calls and cleanup against the current output observer. Cross-caller multiplexing adds lifetime and cancellation races and is deferred.
- The final snapshot is logical completion. It can precede physical cleanup, downstream effects and external delivery. Keep physical settlement, output availability and DAG terminal notification distinct. A separate DAG run retains its own notification and admission rules.
- Retention can remove the projection before observation. Fail explicitly and allow a new lookup subject to existing retention policy. Reconnected callers must obtain a fresh handle on the new host.

## Migration Plan

Review the [contract amendments](artifacts/contracts.md) and synchronize both normative trees before product work. The API is additive to the public surface and requires matching updated packages for callers that use it. Existing stores, pending work, worker capabilities and envelopes require no migration. A rollback first removes calls to the member and then restores the prior package set. No data rollback is involved.
