# R07 legacy resize response: concrete pending compatibility proposal

This is reviewable proposal text, not accepted canonical semantics or production
implementation. The owner question remains pending. Native baseline8debdaae and
the approved tests-only design demonstrate both immediate deadline substitution
and A-capacity/B-snapshot substitution on all three selected providers.

## Proposed public contract addition

Qualify the existing unconditional original-Applied replay sentence and its
scenario to apply to bindings containing a stored response, then add the
following explicit rule for bindings without one. Do not leave both unconditional
return and throw requirements applicable to the same legacy input. Preserve
unknown-pool/invalid-capacity validation precedence and full modern/Conflict facts.

> A resize binding written by an older producer can lack its stored response.
> Exact replay of such a binding SHALL return the original Applied when the
> selected latest full state is that operation's own poststate and proves the
> originally returned values. Otherwise exact replay SHALL throw
> InvalidOperationException indicating that the original response is unavailable,
> without writing state. An unavailable legacy response SHALL NOT by itself
> prevent current reads, a resize with a fresh operation ID, or a known
> changed-intent Conflict.

Add scenarios for latest old poststate replay and unavailable old response after
another committed mutation. Keep the existing modern exact original-Applied
requirement and Conflict facts unchanged. No new public exception type, property,
wire member, SQL migration, authority or execution behavior is proposed.

Exact proposed diagnostic, with the actual operation ID substituted:

`The original response for legacy resource pool resize operation '{id}' is unavailable in the latest committed state.`

This is a compatibility/availability change for old bindings, rather than a claim
that their state is corrupt. History may be unreadable, and arbitrary earlier
reserved/queue/deadline facts are not recoverable from a later full state. Reusing
an operation ID still cannot mean applying a new operation. Migration, if required
by deployment, needs a separately reviewed plan; no read-time repair is implied.

## Exact implementation boundary

In SerializedResourceGovernanceAggregate, retain envelope operation and raw
payload together with validated state/version from the same LoadLatest result.
Existing non-management callers may keep their two-value wrapper; modern replay
continues to use the stored Snapshot first. Parse property presence only on a
missing-response exact replay. Never issue a second head read or a history scan
to assemble the proof, and never mutate the selected state while reading.

Reconstruction requires all of: operation tag pool-resized; A equals the terminal
GLOBAL resize binding by ID/pool/capacity; current A pool capacity matches; and
Snapshot is absent in that binding's same raw envelope. An explicit null is not
absence. On success compute the historical c869b408 snapshot: reserved sum, debt,
per-waiter matching-pool count, minimum nonnull deadline of MARKED held tickets.
Do not use the current all-held-deadline algorithm for an old original response.
Every other missing-response exact replay throws the diagnostic above before any
write. Changed-intent Conflict continues from retained binding facts.

This proof assumes an intact state produced by the inspected selected writers.
Deleting a modern Snapshot can be indistinguishable from actual old absence;
this design cannot diagnose arbitrary forged/deleted JSON as a legacy version.
Rejecting an unrelated subsequent resize even when A's values coincidentally
match is an intentional conservative availability choice, made explicit here.

## Passing successor and reachable controls

All branches run within the same three existing LegacyResizeReplay provider
identities, with independent partitions. No extra outer identities are counted.

| Branch | Required result and independent discriminators |
|---|---|
| Actual old A, no later mutation | Warm manager initialized before A plus cold manager both return exact actual old Applied with null deadline despite a future unmarked held ticket. Current Get still reports that future deadline. Within this branch use a second independent partition with two held Y1 tickets acquired at different times, distinct deadlines, actual old Expire marking BOTH before old A, and a queued waiter. Capture actual old Applied and require exact warm/cold replay with the independently expected MINIMUM marked deadline. This rejects always-null and max-for-min substitutes. |
| Old A then old B on Y | Old B raises Y1 to3 and leaves the old ticket/waiter intact. A exact replay throws the precise unavailable diagnostic, not A capacity paired with B snapshot; full Conflict facts remain. |
| Old A then equal-capacity old B on X | Both old bindings truly absent, A's pool facts unchanged. Global-last proof rejects A even when its response values coincide. This isolates the global-binding guard. |
| Old A then old non-resize marking | Use the actual old aggregate's ExpireTickets operation so A remains global last and still lacks Snapshot, but Operation is tickets-review-marked. The operation-tag guard must reject A; a current writer would also introduce null and obscure this discriminator. |
| Old A then current B | Observe actual native conversion of A's absent Snapshot to explicit null. Exact A is unavailable; full current List/Get, fresh resize ID and both changed-pool/capacity Conflict remain usable, including after further current writes. |
| Explicit-null modern overlay | Honestly labelled corruption probe with latest pool-resized/terminal A/capacity matching. Null alone cannot globally invalidate mixed state; exact replay is unavailable, rather than reconstructed as old absence. |
| Malformed nonnull modern receipt | Native checksummed overlay with capacity mismatch fails visibly before use or mutation, preserving the existing independent Hosting compatibility flank. |
| Modern saved A after B | Return the complete saved A response, including its original deadline/queue/debt, while current reads show B; do not recompute A from the latest state. |

Each call records outcome before its named assertion and binds the exact selected
head, complete response/conflict/error, immutable ticket/waiter facts and native
audit. Replay/error/conflict has zero append/history attempts and changes no W,
author count or governance bytes. New-ID mutation is outside that read-only frame
and has its own exact expected CAS/version/accounting response.

Six source-control targets isolate current-state fallback, dropped operation-tag proof,
pool-local rather than global last binding, current deadline arithmetic used for
historical response, null mistaken for absence, and modern stored response
recomputed. Historical arithmetic has THREE individually attributed variants:
current all-held minimum, always null, and marked maximum. Thus the six targets
currently require eight executed faults and sixteen positive flanks. Each needs
a reachable named failure and two native0 flanks; broad
integrity errors, compilation failures, hangs and skipped rows cannot pass this
successor. Then run all96 rows plus the combined gate, with accepted contract and
prerelease successors, current pins, packages and strict guards/spec validation.

## Proposed prerelease entry

Legacy resource-pool resize records may not contain their original response.
Replay preserves that response when the latest committed state proves it;
otherwise it reports that the original response is unavailable and leaves state
unchanged. Current reads, fresh resize operation IDs and known conflicts remain
available. Modern recorded resize responses continue to replay exactly.

The R07 initial review explicitly requires resolving deployment preference before
this production change. This proposal and subsequent technical review do not
supply that owner acceptance. R08 still requires installed SQL operator journeys
and actual-final-HEAD hosted qualification after R07 completes.
