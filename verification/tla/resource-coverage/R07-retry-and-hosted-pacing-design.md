# R07 tests-only gate: shared-store retry and hosted failure pacing

Entry b730c2e2. Add one missing InMemory correctness identity for the existing
32-conflict retry certification and two provider-neutral hosted schedules. These
are three new rows, not three cases per backend. Existing two relational retry
identities remain within inherited54. Current12x3 management36 + inherited54 +
newmemory1 + hosted2 =93 before LegacyResizeReplay3 (full target96). No production
repair, API/wire or new ordering model is approved by this gate.

## InMemory native exhausted retry

Derive a new InMemory wrapper from the existing GovernanceRetryCertificationTests.
Every CreateProviderServices call/host must resolve the SAME actual selected
InMemory governance store and matching workflow/checkpoint guard store, obtained
from one owned provider registration. Fresh per-root native stores would make the
experiment invalid. Preserve actual provider registration; share the required
interfaces explicitly and dispose the owner only after child hosts. Register the
real provider first (it rejects pre-registered ports), then override the required
ports with those same native instances. Unscoped requests qualify G conflicts,
not an execution of the scoped checkpoint guard.

Reuse unchanged semantic oracles: native held+queued target, other host commits32
real disjoint-pool resizes immediately before victim CAS appends, actual native
Conflict(expected+1) each time, exact exhausted failure, version+32, no target or
original ticket/waiter change, then fresh host same victim operation succeeds at
+33, exact replay stable and changed-intent Conflict. No physical body or timed
backoff claim. The explicit MeasureConcurrentResizeBurst remains observational and
excluded, not a skipped correctness row.

Add compact native evidence to the shared fixture if needed without weakening any
old assertions: actual expected/competing/native result versions32, complete before/
after head/payload references, no victim operation binding in actual state before
recovery, exact ticket/waiter facts and successful/replay/conflict response. Any
added shared assertions/logging require fresh execution of all3 retry identities,
while only the missing InMemory identity is new coverage.

## Real hosted operational-sweep failure and periodic recovery

Add two active tests in the current Hosting.Tests project, outside compile-excluded
OrcaCoreHostingServiceCollectionTests. Start the ACTUAL current
OrcaCoreOperationalSweepHostedService through IHost lifecycle, with real selected
InMemory provider ports, native held ticket and queued rival. No workflow/body is
needed for this provider-neutral resource/host pacing boundary. The held ticket
uses a short review deadline and stays capacity-reserving throughout.

Keep the actual selected SerializedResourceGovernanceAggregate as IResourcePoolStore,
including its real internal scoped reservation closer/ownership capabilities.
A public-only pool decorator in Hosting.Tests would short-circuit real pre-expiry
recovery and is NOT the approved fixture. Do not add a product friend or API.

Instrument its underlying public governance store, forwarding both ordinary and
checkpoint-guarded operations to the actual selected native backing. Seed through
that aggregate before arming. A transparent workflow projection view awaits the
real first empty ListLeaseRecoveryCandidatesAsync in the isolated sweep (after its
actual recovery ListPools), then arms exactly one IOException on the next selected
LoadLatestAsync. With no workflow candidates and aggregate already initialized,
that next read is the real ExpireTicketsAsync storage read. Verification bypasses
the observed store and uses the underlying native store, so it cannot consume the
fault or be counted as a sweep attempt. Log the exact call order, arm, injected
failure, native expiry append and success; do not claim a counter at an unobserved
method boundary. All later recovery/discovery/statistics calls forward normally.
The exception is a controlled storage-call failure, not a physical provider outage.
Actual HostedServiceFailureBoundary and PeriodicTimer remain production code.
Do not use CollectOnceAsync as hosted evidence. Run only the actual operational
sweep as IHostedService; unrelated default host pumps would add unrelated timers.

Use a TimeProvider view over FakeTimeProvider. Capture actual CreateTimer due time,
period, callback/disposal and creation instant; first await confirmed timer
installation outside provider locks/turns, not merely the logger or first attempt.
No blocking sleep for timing assertions. Run continuations asynchronously and use
named bounded races against unexpected timer/operation/service completion so a
skipped-delay mutant fails without hanging. Preserve cancellation cleanup.

Choose unequal positive durations, e.g. backoff5s and sweep interval20s, review1s.
First startup sweep fails at the identified expiry G read at T0. Failure delay
is installed; before5s there is no second sweep storage attempt or release. At5s the failure boundary returns and the periodic timer is
created. There is still no immediate retry. No second sweep storage attempt at T24; at T25
(backoff plus interval) the real next sweep expires/marks the original held ticket,
commits the exact native tickets-review-marked operation, keeps exact capacity/
identities and the rival queued, and completes its actual
operational sweep/log/statistics path. Record native heads and sweep/clock/timer
observations at each boundary, separately from verification reads. Stop/join host
and service; later clock advance performs no extra storage call.

Second schedule stops/cancels while first failure delay is held. StopAsync joins
ExecuteTask with cancellation semantics; delay timer is disposed BEFORE advancing
fake time (StopAsync timeout is not settlement), no second sweep storage attempt,
no review/release/grant/write. Advance fake time beyond both deadlines after stop
and assert no latent work. Capture exact native state before/after and counters.
Finally always stop/join before disposing dependencies, including on named failure.
A real-time fixture watchdog is separate from the faked production clock. If a
cancellation-ignoring delay mutant is detected, record the named failure first,
then advance/drain fake waits in bounded cleanup to avoid hiding it with a hang.
Positive stop evidence must settle without that cleanup clock advancement.

## Controls and completion

Existing scope is tests first; failures need fixture-vs-product diagnosis before any
repair gate. Reachable controls: skip failure delay, retry immediately instead of
waiting the first periodic interval, ignore stop during delay, or bypass a real
native conflict (only with a faithful reversible fault that reaches its named
property). Require actual named native failure/all16 counters, two passing flanks,
raw patch/reverse-check and source restoration. A timer registration witness is
not an exporter, OS process restart, physical stop or fairness/liveness proof.

Astra6.2 reviews concrete timer/shared-store design before code, then implementation
and exact evidence. Re-discover compiled active/excluded names; do not count
compile-excluded old hosted fixtures or the explicit burst. Final combined R07 still
requires legacy policy/test, current pins/inventories, inherited36 model profiles,
regressions/packages/API/guards/specs. R08 installed SQL and actual final-HEAD hosted
CI remain open. Keep master/parallel checks at least30min and before review/commit,
preserve primary checkout dirty work, commit the reviewed coherent phase and
continue automatically. No legacy compatibility approval is inferred here.
