## Context

Depends on `version-workflow-and-event-contracts` and the execution owner at `15b42f9e`. DurableWorkflowDriver defers a missing version. DurableWorkflowRuntime can instead poison an accepted start when the local worker knows another version. WorkflowEventOutboxPump classifies a missing payload type as permanent. DurableInboxContinuationPump accounts for ordinary conflicts as failed handoffs. These disagreements can make correct data depend on which worker polls first.

## Goals / Non-Goals

Apply one eligibility rule before selection and after activation. Preserve availability of independently authorized control and provider work. No scheduler service, worker directory, global backoff for unsupported work, new leases, or exactly-once physical effect guarantee.

## Decisions

### Select trusted local capabilities

Install an immutable local snapshot after successful catalog validation, indexed by exact definition ID, version, plan and manifest digest, store incarnation, configured partition and worker role. Event readers and writers are separate exact name/version/schema sets. Include approved member readers of typed subscriptions. Publish requires a registered dispatcher and local support for its declared outbound mappings. A Durable engine with no registered workflows can dispatch with an explicit writer mapping. No new host role is needed. Document 17 reader/writer declarations are copied at DI setup. Dispatcher presence alone grants no writer capability. Callback-only registration installs readers but no pump. A pinned dynamic reader may lie outside a manifest. Carry the exact nominal reader requirements of all live typed waits and pending resumes through checkpoints, activation indexes and wakes until discharge. Filter and revalidate cold, inline, expired-owner and regular drives on those requirements, even when a same-shape replacement has the correct plan. Preserve opaque bytes and the original deadline if no compatible reader exists. A byte-only match requires trusted wire and obligation proofs and must transfer the captured reader requirement atomically before cancelling its timer. Callback-only hosts need ingress mappings without a workflow executor. Advertise only configured, verified mappings. Rebuild on catalog change. An empty set grants no executable claims.

| Work | Selection and recheck |
|---|---|
| Start, DAG child business execution, continuation, recovered executable, reactivation | Require exact definition, plan where present, input binding, supported formats and installed executor. Resolve the pinned target via durable binding before ranking. Recheck inside the live grant before author admission. |
| StartOrDeliver pending | Filter by exact requested ID/version even before an instance exists. Only a matching owner can compare a not-yet-bound input. The start key transaction still elects one binding. |
| Correlation, direct, fanout and subscription inbox | Callback acceptance, indexing and an independently authorized byte-only match may run without code. For target decoding and business execution require the instance binding and concrete reader. Unbound correlations remain searchable by route. A committed byte-only match preserves a compatible continuation. |
| Workflow-event outbox | Select by verified writer, serializer shape and configured transport mapping before taking an exact claim. Decode using trusted local factories. Keep lifecycle, control and addressed DAG dispatch kinds separate. |
| Timers, owner recovery and operations | Preserve expiry discovery, deadline election, control intent, unentered claim release, proven return, lease review and reconciliation even when no executor exists. Rehydration that invokes application code requires the matching capability. Keep queued work discoverable after a control-only turn. |
| Ephemeral | Validate local handles, reader bindings, dynamic contracts and shutdown admission. No remote takeover. Reject an unavailable local capability before changing state. Serialize deduplication and match on the instance owner. |

Capabilities are selection hints. A verified grant or exact dispatch claim still fences commits. Recheck membership and store incarnation after selection and before use. On loss, release only the exact claim or leave a bounded recoverable wake. Keep prepared side effects governed by the existing operation and disposition rules.

### Filter before limiting

Pass a set of local keys to the provider in the claim call. Filter before ordering, per-instance ranking, LIMIT and lock/claim under the same transaction. Use a relation of keys and indexed join to the durable binding, retaining skip-locked fairness and active-claim exclusion. Index pending starts and outbound rows by their own coordinates. Never deserialize arbitrary payloads to discover eligibility. Unbound or missing projections require a separate bounded, wrapping repair scan against authoritative facts with no execution permission. A giant unsupported prefix must neither starve eligible work nor reset failure counters. Reject unfiltered legacy claims for version-dependent kinds. Keep the three every-host DAG child control claims (start, join and cancel) and the separate DAG-ready coordinator path of DR-037/041. Child start can bind a key and enqueue work without running Init under that claim. Preserve parent wake and cancellation ordering independently. Keep the existing expired-authority scan live independently of ordinary throughput. Include retry scans, inline dispatch and recovery paths. InMemory uses the same predicates under its store lock. SQL Server preserves its transaction ordering.

### One disposition table

| Observation | Action |
|---|---|
| Missing local registration, reader, writer, partition role or optional mapping | Defer without workflow park, poison, semantic retry, consumption or delaying a capable peer. Surface pending count and oldest age. |
| Busy owner, stale snapshot, lost grant, newer route revision | Reload or yield. Preserve the winner and wake. Separate these from provider faults, including in the inbox pump. |
| Actual transient provider or dispatcher failure | Apply bounded per-record retry under existing policies. Continue independent records. |
| Proven incompatible bytes or binding, explicitly invalid record | Keep stable failure evidence against the affected delivery, intent or publication. Preserve prior acknowledgement and unrelated recipients. A conflicting local deployment fails registration instead. |

Per-process retries use bounded local polling with jitter. Durable clocks still determine deadlines. No automatic ageing into poison for eligibility. Enumerate per-version details through bounded operational diagnostics. Export aggregate pending age and deferral reason with low-cardinality labels. Distinguish a backlog from proof that no worker exists. Selection replaces claim-and-reject loops which consume leases and starve older versions. A centralized capability directory would add liveness dependencies without replacing final checks.

## Risks / Trade-offs

Mixed-version filters increase query cost. Benchmark small and large sets and skewed queues. Simulate loss after claim, mapping withdrawal, stale release after reassignment and store restore. Check claim receipts by worker and attempt even when no data was dispatched. Rebus transport endpoints must understand their input before acknowledging it. Use version-compatible adapters or a stable envelope reader to avoid old consumers discarding new traffic.

## Migration Plan

Coordinate with the catalog schema change. Provision eligibility indexes, deploy compatible dispatch and reader mappings first, then enable new starts. Keep older versions until their pending starts, consumers, publications and retained results drain. Detect stale pending work before removing support. Fence legacy writers. Rollback requires capable workers for all accepted versions. Never repoint accepted work to an older version.

## Open Questions

Select physical query plans from provider measurements. Eligibility, fairness and control-only progress are required regardless of plan.
