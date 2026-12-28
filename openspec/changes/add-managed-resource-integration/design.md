## Context

This future change depends on the [ordinary resource contract](../add-shared-execution-resource-limits/design.md). The earlier long-step experiment measured 16 jobs with 20 seconds of computation, a 100 ms save and five seconds of notification. Guarding the entire body took 147.68 s, managed calls 26.09 s and splitting steps 26.49 s. The difference between the latter two gives little reason to expand v1. Split steps also retained completed calculation across a retry.

## Goals / Non-Goals

Support real call boundaries and dynamic resource selection where splitting would expose non-serializable intermediate state, break a session or cause excessive checkpoint traffic. Keep steps free of raw synchronization handles. No transparent interception, automatic SQL rewriting, database client packages in Core, or promise to checkpoint a suspended CLR stack.

## Decisions

1. Compare an explicit operation descriptor on an injected adapter with a split workflow using the same policy and business checks. Resolve the actual canonical key and class once per physical call. Model a session-bound operation as a single adapter call with stable session identity, including reconnect semantics. Only claim per-connection limits if the adapter can prove that identity. Otherwise retain logical lanes.
2. Treat A+B and C as mutually exclusive in a step for the first evaluation. Reject known mixed bindings during validation. Carry a runtime execution marker across async and DI boundaries. Reject an indirect managed call inside any admitted step, lexical lease or another managed call before debit, waiting or I/O. Resolve aliases before comparison. No implicit permit reuse or guessed ownership. Allow multiple sequential calls after confirmed return.
3. Use a unique child call identity under the physical dispatch with independent start charges and exact return. Bind distributed validity to live call evidence and parent fencing. A live sibling or still-running parent cannot extend a finished call. The adapter tracks the actual physical operation through asynchronous cancellation. Never release on a wrapper task returning early.
4. A callback already inside user code cannot transparently park and resume on a different worker. First evaluate bounded asynchronous in-process waiting with cancel propagation and measured worker occupancy. Treat process loss as whole-step recovery under existing retry and idempotency rules. Reject an adapter that would need to replay a partial stack. If durable mid-step suspension is necessary, require an explicit serializable continuation in a separate design before adoption.
5. Benchmark one failing save, an acknowledgement lost after commit, independent keys for slow and regular work, a session reconnect and contention with unrelated workflows. Compare repeated calculation, peak calls, checkpoint size, grants, queue age, cancellation and crash recovery. Use the same downstream idempotency key across retries.

## Risks / Trade-offs

A waiting adapter may retain a worker or an application lock. Bound the experiment and reject configurations with cyclic acquisition. A business retry can repeat pre-call effects. Teach idempotency and explicitly demonstrate this difference. Connection pools can repurpose a session, so dynamic labels alone cannot guarantee per-session rates.

## Migration Plan

Keep the adapter opt-in and versioned. Drain existing calls before removing a binding. Move one step at a time from A+B to C in a new definition version. Reject simultaneous bindings throughout migration. Keep the split workflow as a rollback path.

## Open Questions

Which observed application cannot use split steps? Does the benefit justify worker retention or an explicit continuation API? What minimum evidence can a connector supply about physical completion? Defer adoption until answered.
