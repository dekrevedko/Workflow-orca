## Context

The [proposal](proposal.md) addresses two independent delays in [#76](https://github.com/dekrevedko/Workflow-orca/issues/76). The [hosted loop](../../../src/OrcaCore.Durable.Hosting/Services/OrcaCoreContinuationPumpHostedService.cs) awaits its entire claim batch before another poll. The [pump](../../../src/OrcaCore.Engine.Durable/Driver/DurableContinuationPump.cs) lets ordinary dispatch follow an admission immediately while recovery ignores the returned scheduling decision. The [executor](../../../src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.cs) also uses one hint for two different states, namely a committed admission and a retry ready for admission. A timer can fire on time and still leave a body waiting for the next scan.

## Goals / Non-Goals

Ephemeral executes locally. Durable executes locally under one active instance owner and can resume on a compatible host. DAG orchestrates independently owned child instances across hosts. Keep those placement rules visible in the contracts and diagrams. Limit the implementation to Durable scheduling and verification of the existing boundaries.

Preserve cooperative fibers, the current claim selectors, versioned plans, continuation records, timeouts, grants, public options, retry policies, resource limits and application delivery semantics. No new broker, permanent host assignment, remote branch executor or changes to [#77](https://github.com/dekrevedko/Workflow-orca/issues/77) evidence.

## Decisions

### 1. Separate work discovery from the decision to run

Ordinary claims, expired-grant recovery and local committed successor work supply an instance key. The existing serialized instance authority alone admits a segment. A common policy interprets the committed result for all three inputs. An inline start or command that yields uses the same decision rules, preserves its existing response boundary and hands unfinished work to durable scheduling. It cannot bypass a pump limit by recursively starting another pump turn. Callback-only ingress never runs a body.

| Observed result | Owner action |
|---|---|
| Current admission committed | Offer one fresh single-command segment for that exact admission on this worker if eligible |
| Zero-delay retry ready | Offer a fresh attempt admission first, then a dispatch only if admission commits |
| Runnable but segment exhausted, contended or local limit reached | Preserve a committed successor and yield to other eligible keys |
| Parked, terminal or conclusively stale | Settle the exact claim from durable evidence using DR-034 |
| Busy, ambiguous commit, stale authority or lost eligibility | Stop new business entry. Reconcile or defer while preserving the last recovery path |
| Pending control, deadline or cleanup | Service the elected control or settlement through its existing authority before new business entry |

A hard budget, mandatory yield or winning control takes precedence over a local hint. In particular the [executor](../../../src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.cs) can return both `BudgetExhausted` and `ImmediateDispatchPending`. Retain the exact durable successor and release the lane and host turn. Only a fresh, fairly scheduled turn with capacity and current authority may pick up that admission, including on the same worker. Never discard an outstanding admission merely because the previous segment yielded.

A newly admitted policy retry advances the ordinal exactly once and gets its own attempt deadline at admission, subject to the absolute workflow deadline. Under CR-019 a possible entry interrupted by host loss may instead permit physical redispatch of the same attempt. Preserve its operation, ordinal, deadline and budget. Require a fresh dispatch identity, one winning commit and all CR-081 evidence for protected work. After possible protected entry, require exact return or trusted proof of process death and preserve unresolved external-effect obligations. An ordinary hint can never prove non-entry or justify re-entry.

Each segment reacquires or verifies a live grant, checks committed version and binding, generation, fiber, operation, attempt, admission witness, absolute deadline, cancellation and protected obligations. Retain locality by preferring the current compatible worker when safe. A fresh segment gives no extension to a deadline, lease or expired epoch. Cold waits release authority. A transfer never confers certainty about an external effect.

### 2. Bound local follow-ups

Use the existing shared segment budget for pump contention. For the first implementation allow at most three consecutive extra single-command segments per visit, at most one zero-backoff retry admission and at most two dispatch opportunities. Stop sooner under DR-051, stop requests, loss of authority or fairness constraints. Check admission budgets between commands. Never reset a segment in place or exceed the smaller applicable per-turn limit. If a boundary leaves an admission pending, preserve its precise recovery obligation. Do not depend on a local callback to reconstruct it. Measure the cap with a hot key, one slot and an unrelated ready key.

Charge every new segment to the same visit before creating its segment context, including the [inner driver loop](../../../src/OrcaCore.Engine.Durable/Driver/DurableWorkflowDriver.cs) after `Yielded`, opportunistic `PolicyBoundary`, `ContinuedAsNew` and conflict reloads. A visit starts on outer admission and ends when the host gives up its scheduling opportunity. Carry its remaining limits across driver calls, owner reacquisition and generation changes. A pending start rejection and the original failure cursor must survive a yield. A visit cap may stop new business admission but must never interrupt required outcome settlement. The upper bound of three extra segments applies even if some do no useful work. A smaller mandatory budget always wins.

A single additional drive in recovery helped the ordinary retry but left a second delay for zero backoff. An unbounded loop would allow one large workflow to monopolize admission.

### 3. Refill workers without unbounded prefetch

Use one host-local continuation admission loop with a fixed worker budget shared by expired-owner recovery and ordinary work. Capacity belongs to this pump. Independent hosts and unrelated dispatchers retain their own limits. Reserve permits before claiming ordinary work. Limit the claim to the smaller of reserved capacity and configured batch size. Release unused reservations promptly on empty, filtered, failed or coalesced reads. Hand one permit to each selected instance group until its visit and claim cleanup finish. Bound outstanding claims, pending keys and tracked tasks. Preserve each delivery identity even when multiple records name the same key.

Use a rotating selection between due recovery and ordinary work when both are available, retain the recovery scan cursor and place a yielded key behind known peers. Do not reserve capacity across storage backoff or while awaiting a new signal. Keep the existing promotion and inbox sweeps scheduled independently of a pulse storm. Once capacity opens, observe completions and try eligible work without waiting for every member of an earlier batch. Do not poll continuously on a busy or incompatible prefix. Preserve capability filtering before claim and revalidation before dispatch. Controls, lease renewal, physical returns and cleanup retain independent service.

The [prototype](artifacts/verification.md) overlapped batches and sampled the current semaphore count. A sample can race another claimant. Reserving capacity and tracking work through teardown avoids that race. Preserve the existing hosted failure boundary. Observe all faulted tasks, back off transient failures, distinguish engine failures from business failures and release unresolved claims conditionally. During shutdown stop new admission first, drain previously admitted work inside the existing shared deadline and leave a durable recovery path for anything unresolved. Never treat shutdown as workflow cancellation.

### 4. Use internal notifications only to shorten idle time

Keep the internal `continue` outbox as durable work. After a successful local commit leaves runnable work, signal the admission loop. Timer firing is the first producer. Subsequent producers share the same hook when they commit a runnable successor. A bounded, nonblocking, coalesced pulse is sufficient because a wake causes a normal eligible claim. No payload, business command, host route or additional persisted queue is required. If a pulse arrives while busy, remember at most one pending rescan. Recheck pending work when a permit returns. Keep periodic polling and expired-owner discovery on independent deadlines even during a flood of pulses. Never bypass transient backoff, authorize execution, reset a claim, or acknowledge delivery from a signal.

A direct peer message could reduce cross-host latency but would introduce addressing and delivery concerns. In this scope a remote eligible worker discovers the durable obligation through its ordinary polls. DAG ready hints and observer acknowledgements keep their own protocols.

## Risks / Trade-offs

- A smaller claim may increase database trips. Compare claims per completion, idle queries, queue age and p95 entry delay at fixed concurrency. A scheduling opportunity is not a latency guarantee.
- A stale hint or an overlapping recovery scan can find an active owner. Recheck authority and keep old claim identities separate from a successor. A late outcome cannot overwrite a winning control.
- One truly occupied slot cannot service another body. Test progress after release and independent control service while saturated. Preserve physical settlement and quarantine.

## Migration Plan

No storage or application contract format change. Review and adopt the [numbered amendments](artifacts/contract.md) and [delta](specs/durable-runtime/spec.md) together. Roll out to a test partition with mixed worker versions and compare against the same workload. Existing hosts can continue consuming the unchanged records. On rollback, drain new admission, preserve pending claims and restart the preceding binary with its polling path.

## Open Questions

The initial follow-up bound and query cost need measured validation. Any change to limits requires fresh fairness evidence. No public tuning surface is proposed.
