# D01 — resumed durable metadata test design

Date: 2026-11-28. Status: [TEST design approved by Astra 6.2](D00-astra-review.md);
G1/G2 implementation-design approval remains required. D01 source,
new tests, migrations and model changes have not started. [D00 inventory](D00-coverage-inventory.md)
records the actual compiled baseline and source gaps.

Design anchor: `8e49d57b5ea3e2e61f6cbc7271415079d87664d8`, incorporating master
`131cfbd01e225c942ddc6d920839f812c0a3cbef` and the reviewed shared envelope's
nullable `CausationEventId`. Refresh and integrate master before D01, before
review/commit and at least every30minutes while active; re-audit parallel changes.

## Observable contract and independent oracle

The governing [shared step contract](../../../openspec/specs/workflow-contracts/spec.md)
requires resumed contract/version, event/correlation/causation identity, occurrence
and fixed-codec payload. [Wait contracts](../../../openspec/specs/event-routing-and-waits/spec.md)
require explicit compatible descriptors and forbid deriving routing identity
from CLR/assembly names or discovery scanning. The original inbound causal event,
the consumed inbound event's own ID, the matched fact's ID, and its command
causation are four distinct identities.

Every new fixture supplies its expected values before calling the engine:
descriptor name with version7, event `E`, original cause `C` or null, correlation
`R`, known fixed-codec bytes and an offset input timestamp. Set input occurrence,
matching clock, replacement clock and later publication clock to distinct
instants. Assert UTC equality against the independently chosen input instant.
Never use pending.MatchedAt, another production mapper or returned envelope data
to generate the expected metadata. Keep the match fact's own commit timestamp,
EventId/CommandId/CausationId semantics intact; do not repair input time by
overwriting the fact's own occurrence time.

At the first eligible business invocation, capture all public envelope fields,
typed materialization and execution identity. Assert exact data, detached payload,
and typed rejection behavior. A following step/retry receives no second envelope.
Correlate exactly one WorkflowResumeConsumedEvent to the matched wait and compare
pending/checkpoint state. That fact carries WaitId, not MatchedEventId; derive the
relationship from the recorded match for that exact wait.

Public acceptance alone is insufficient: inline advancement can fail after durable
acceptance. Require actual body capture, committed match/consumption facts, the
expected inbox disposition and terminal/output or explicitly asserted parked
checkpoint. Assert unexpected faults immediately; bounded waits only detect hangs.

## Blocking implementation design gates

Approval of this TEST design does not approve a new persistence representation.
Resolve both gates and obtain Astra review before D01 product source changes.
They are engineering design work within D01, not an invitation to silently weaken
the acceptance tests or ask the owner to choose an internal encoding.

**G1 — metadata persistence and old records.** Specify the fields and all writers,
reducers, checkpoint/loader mappings, event codec/source-generation context,
provider roundtrips, public/internal compatibility and exact API/package impact.
Carry original occurrence/cause separately from fact match time/command causation.
Before changing source, capture actual old-format fact and checkpoint bytes from
the anchor, then test those bytes with the new reader. Historical records cannot
recover information never stored: explicitly review a deterministic null cause
and old MatchedAt fallback, retaining kernel-driven registered-wait fallback.
Do not default missing old occurrence to the current clock. Do not claim rolling
upgrade, old-writer/new-reader/new-writer/old-reader symmetry or mixed-version
interop from one additive-read test. Review any provider schema/document-format
change and required fresh prerelease database policy before implementation.

**G2 — dynamic typed descriptor recovery.** A dynamic descriptor returned by
StepResult is available at registration, but is not an authored structural wait
descriptor in the compiled plan. Current type/codec registries are forward-only;
there is no universal reverse event-descriptor catalog. Choose and review a
feasible persisted/local binding strategy across a genuinely new process.
Do not assume Type.GetType, arbitrary assembly loading, reflection scanning or an
unrelated outbound factory supplies a trusted binding. Name/version remain the
routing identity. Decide whether preservation requires the public generic
descriptor instance or instead a separately verified payload binding for
GetPayload<T>; document how that satisfies the existing contract. A compare-only
binding verifier does not by itself reconstruct a generic descriptor. Add an
explicit runtime-type assertion only if that stronger public guarantee is chosen.
No new public registration/catalog API or weaker wrong-type behavior may enter
without a separately reviewed contract/amendment path.

Use the existing owning contract for a conformance repair. If either gate changes
product semantics or public/persisted compatibility, prepare the focused OpenSpec
proposal/amendment, synchronize approved normative changes and run required gates
before product source. Do not reopen completed E06 history or change its verdicts.

## Schedule families

Use public authored workflows and actual provider ports. The standalone public
`AddOrcaCoreDurableEventIngress` role supplies callback-only acceptance without
inline drive, enabling Received-before-registration schedules. A separate driver
can own the same provider ports. Use existing internal driver-budget/provider
barriers only to stop at real committed boundaries and label their integration
scope. A raw envelope helper that cannot accept a cause is not a sufficient
normalization test. Include representative actual public DI/ingress execution.

| ID | Required schedule and assertions |
|---|---|
| T01 — metadata matrix | Structural/dynamic × typed/payloadless × already-active wait/buffered Received-before-registration × null/present original cause: 16 InMemory schedules. Version7, separate clocks and IDs in every row. Capture original metadata in first eligible body, one consumption and successor absence. |
| T02 — exact typed access | In every typed row materialize with the known correct descriptor, then reject a distinct payload type with the same serializable JSON shape, name and version. Wrong name and wrong version also reject. Using a deliberately incompatible JSON type would test deserialization failure rather than descriptor binding. Payloadless rows preserve metadata and report absence of payload through the actual public contract. |
| T03 — replay and checkpoint cuts | Active-wait delivery writes a matched tail without its own checkpoint. First reload that tail, then force a one-command attempt-admission checkpoint before any body and reload with zero tail through a fresh store/runtime view. Buffered registration already writes registration+match+checkpoint+Applied atomically. Assert both checkpoint writers and the active replay-to-materialized-checkpoint path. At least structural and dynamic typed rows must reach the explicit zero-tail cut. |
| T04 — pre-consumption handover | Separately stop at structural Delay, command-budget/attempt-admission yield and queued step throttle, with attempt deadlines disabled. Pending metadata remains and no consumption fact exists before eligible body dispatch; after release the body receives exact metadata and its committed transition consumes once. Use actual clock/timer or throttle admission signals, not sleeps. |
| T05 — entered-body retry | Structural and dynamic typed consumers each fail once after recording the envelope, with zero and positive backoff. Before advancing a positive-backoff timer, assert one consumption fact, no orphan pending resume in aggregate/checkpoint and a cleared old resume reference. Reload, fire the actual claimed timer and drive retry: no envelope, same StepOperationId, next policy ordinal and expected business result. Do not infer physical exactly-once execution. |
| T06 — successor isolation | First consumer returns a new dynamic wait B or proceeds to B. An exact E1 replay remains duplicate and a changed-cause repeat conflicts without consuming B. Supply distinct E2 and assert B receives its own metadata once; inspect IDs and inbox dispositions before the final result. Reuse current dedup/event-timeout assertions rather than duplicating unrelated timeout cases. |
| T07 — causal publication | Submit E with non-null original C, capture C in the resumed context, then publish. Outbound causation is E, not C or the matched fact's generated ID; outbound occurrence is the independent publication clock. Also retain the null-cause control and exact codec detachment. |
| T08 — old bytes and kernel fallback | Replay old-format fact/checkpoint byte fixtures captured before source changes, missing-field inputs, and an actual internal DurableWaitMatchedCommand with a registered wait and no inbound envelope. Require the approved deterministic fallback without fabricated original cause/time. Do not describe this internal control as a supported external-job integration. |
| T09 — real provider cold restart | Minimum four explicit controller cases: PostgreSQL and SQL Server each cover active dynamic typed input plus buffered structural typed input with non-null C. Seed using actual public callback-only ingress/real provider persistence. Active path includes matched-tail reload followed by a new materialized pending checkpoint and zero-tail reader; buffered path reloads its atomic checkpoint. Use a new process, provider object and DI container, no cached descriptor or shared in-memory state. |

The minimum matrix is intentionally factored rather than multiplying all16 rows
by all providers and cuts. Typed dynamic restart must choose a descriptor absent
from every structural wait and Publish in the definition. Ensure a cold worker
does not incidentally populate a global contract cache before recovery. With a
compare-only binding design, verify strict correct/wrong typed access; with a
generic-descriptor guarantee, additionally assert its actual generic runtime type.

The pre-entry expired-attempt branch is a separate D04 policy question: durable
admission can precede body entry and the deadline can expire while queued. Primary
D01 handover fixtures have no attempt timeout. Do not infer that the first physical
invocation must receive an envelope when a prior logical attempt expired without
invocation. Record any interaction exposed by the repair for D04 review rather
than changing timeout/attempt authority as a side effect of metadata work.

## Test placement and deterministic mechanisms

Extend or add compiled siblings of
[StepContextDurabilityTests](../../../tests/OrcaCore.Engine.Durable.Tests/Driver/StepContextDurabilityTests.cs),
[DurableEventContractVersionTests](../../../tests/OrcaCore.Engine.Durable.Tests/DurableEventContractVersionTests.cs),
[DurablePublishTests](../../../tests/OrcaCore.Engine.Durable.Tests/Events/DurablePublishTests.cs)
and the current facade/fixed-codec ingress tests. Do not place new facts in one of
the 55 excluded durable files or resurrect whole historical suites. Keep old
version/payload/one-use tests and strengthen the remaining seam.

Use provider append/accept completion barriers, controlled TimeProvider and
committed positions. Drive bounded segments and assert the exact intermediate
journal/checkpoint cut. A tail-suppression adapter must first verify the underlying
checkpoint contains the committed pending resume, then expose zero tail; it
cannot manufacture pending data. Capture wait/event/attempt IDs before assertions.
Release every gate in finally, observe worker failures and dispose provider/host
resources. Never pause inside a source operation that is atomic to competitors.

Put shared DB assertions in provider certification or a narrowly owned test helper.
Reuse the actual child-process controller patterns in Hosting.Tests and fresh
database fixtures. Existing restart tests use explicit xUnit execution; preserve
that lane and prove every expected method/case ran. Default VSTest discovery does
not execute explicit tests. A replacement runtime over DurableTestStore is real
InMemory integration, but does not supply cold-process or database-reopen credit.

## Formal scope and challenged oracles

Reuse the current 40-profile wait/event-timeout/continuation-lease/step-outcome
baseline. No new TLA+ fragment is required for deterministic metadata preservation
at entry. Review consume/checkpoint/wake action correspondence if the repair
changes those boundaries. Add a bounded profile only for an identified missing
interleaving, keeping metadata values opaque rather than modeling JSON or CLR
type reflection. Existing step-outcome retry is zero-backoff and does not certify
positive-backoff pending cleanup. Safety must not depend on fairness; progress
retains explicit clock/recovery assumptions and both temporal removal controls.

After each repair, challenge representative actual source cuts in isolated
temporary worktrees, and retain the intended assertion plus adjacent passes:

- Drop original cause in the active match writer.
- Substitute match time in the buffered-registration writer.
- Drop the new field in checkpoint creation or reload mapping.
- Restore the five-argument resumed-envelope call to discard cause.
- Weaken dynamic binding to allow the compatible-shape wrong payload type.
- Omit consumed wait IDs on positive-backoff scheduling, leaving the orphan.
- Clear the resume during pre-body admission/queue handover.
- Replace the approved missing-old-time fallback with the current clock.

Each control must fail its targeted assertion, not parsing, compilation, unrelated
timeouts or incidental JSON incompatibility. Restore exact source bytes and rerun
the affected positives before removing the isolated worktree. Extend this list
only when the approved implementation introduces another meaningful cut.

## D01 evidence and completion gate

1. Refresh master and the D00 inventory. Complete G1/G2, with independently reviewed
   feasibility/compatibility and any required OpenSpec/API/package approvals.
2. Capture old bytes and add independently expected failing regressions before
   repair. Assert actual source boundaries, not only returned Accepted.
3. Implement the minimal reviewed conformance change. Freeze a clean integrated
   commit and record all expanded test names, profile/config hashes and provider
   versions before final qualification.
4. Execute exact targeted cases and source-removal controls, full current durable
   and core suites, current InMemory certification and appropriate hosted/shared
   guards. Build/pack affected packages and compare exact API/source/assembly
   records whenever public checkpoint/event members change. Reconcile all
   declaration/disposition and immutable-history fixtures through their maintained
   generators/guards; do not weaken them to accept the repair.
5. Run four existing model suites through model-aware validation, including the
   sole-property temporal counterexamples. Update affected CI triggers and add a
   focused D01 runtime/explicit-provider lane as needed. Check exact nonzero
   discovery, zero skips, native exits and every expected case; distinguish
   discovery identifiers from ClassData runtime expansion.
6. Retain portable raw inputs, journal/checkpoint observations, TRXs/explicit-runner
   XML, logs, old fixtures, mutations, restored-source hashes and package/provider
   identities. Obtain Astra implementation/evidence review after the final master
   check. Claim only the actual local/hosted, provider and compatibility lanes run.

D00 may close after inventory and TEST-design approval. D01 remains unstarted;
G1/G2 are required implementation-entry work. An unresolved binding representation
must not be disguised as a complete implementation design or used to drop T02/T09.
