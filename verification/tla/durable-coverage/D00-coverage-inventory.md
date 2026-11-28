# D00 — durable execution coverage inventory

Date: 2026-11-28. Status: complete; [inventory and D01 test design approved by Astra 6.2](D00-astra-review.md).
Baseline collection began on 2026-11-27. No D01 implementation is part of D00.

Branch: `codex/durable-tla-coverage-plan`, worktree `X:/oc-durable-tla-plan`.
The baseline is `8e49d57b5ea3e2e61f6cbc7271415079d87664d8`, tree
`cbdf5fde0b9c48baa077219326b6f4efc8c698df`, carrying the reviewed ephemeral area
and its shared-envelope changes. Master `131cfbd01e225c942ddc6d920839f812c0a3cbef`
is an ancestor, fetched at entry and periodically during inventory. The primary
certification worktree and its uncommitted changes were left untouched.

The [durable area plan](../../../docs/implementation/tla-durable-verification-plan-2026-11-27.md)
defines D00–D07. This inventory covers durable execution/messaging foundations;
resource governance and DAG orchestration retain their separate area scope.
The [D01 design](D01-resumed-metadata-test-design.md) addresses the first missing
seam, with explicit pre-implementation decisions rather than an unreviewed repair.

## Actual compilation, discovery and execution

MSBuild's evaluated Compile items were captured for eight current projects and
compared with the maintained declaration crosswalk. Every owned active path
matches; linked support is recorded separately. No excluded source was enabled.

| Project | Physical files / declarations | Compiled owned files / declarations | Excluded files / declarations | Listed identifiers | Fresh execution |
|---|---:|---:|---:|---:|---|
| Engine.Durable.Tests | 85 /415 | 30 /131 | 55 /284 | 158 | 158 passed |
| Core.Tests | 59 /310 | 40 /216 | 19 /94 | 366 | 408 passed |
| ProviderCertification | 29 /102 | 29 /102 | 0 /0 | 162 | 162 passed, InMemory |
| Hosting.Tests | 33 /119 | 29 /103 | 4 /16 | 169 | Discovery only |
| Providers.PostgreSql.Tests | 9 /71 | 9 /71 | 0 /0 | 174 | Discovery only |
| Providers.SqlServer.Tests | 8 /42 | 8 /42 | 0 /0 | 145 | Discovery only |
| DeveloperSurface.Guards | 52 /197 | 52 /197 | 0 /0 | 338 | Four inventory/accounting guards passed |
| Acceptance.Tests | 29 /64 | 18 /37 | 11 /27 | 37 | Discovery only |

These are project-wide counts, including shared and adjacent functionality; they
are not a count of independently verified durable requirements. ProviderCertification
also links `Hosting.Tests/DagEventStoreProbe.cs`, a support source with no local
test declarations. Inherited certification cases are represented by their actual
executed display names rather than counted again as new declared methods.

Core's two nonserializable ClassData methods are each listed once and each expands
to 22 cases at runtime, explaining 366 versus 408. The fresh Core TRX is checked
against the independently reviewed 408-name E07 authority. Durable and in-memory
certification results match their exact 158/162 listed names. Every passing run
has native exit0, unique names, successful completed summary, consistent outcome
counters and zero skips/failures. Discovery-only and explicit restart cases earn
no passing credit. The 338 guard identifiers include the separately classified
ExpectedRed lane; D00's four green checks are the crosswalk and task-accounting
guards, not a claim that all 338 ran.

The current global crosswalk remains 441 physical files /1,838 declarations,
285 active files /1,150 declarations and 866 logical retired dispositions.
Eight inspected projects account for 304 physical files /1,320 declarations,
215 active files /899 declarations and 89 excluded files /421 declarations.
The global retired ledger is not the arithmetic difference between these totals.
Its independent dispositions remain pinned by the maintained guards.

Prominent excluded examples include `Driver/DurableStructuredFiberDriverTests`,
`DurableDriverReviewedAcceptanceTests`, `DurableDeadlineExecutionTests`,
`DurableFiberEnvelopeMapperTests`, old aggregate wait/checkpoint tests and saga
fixtures. Their names and assertions explain history but establish no current
coverage. Active replacements receive only their actual assertions, not blanket
semantic equivalence with those files.

## Existing formal fragments and their fit

The four execution models were rerun at their committed bounds with the existing
checksum-pinned runner. All 40 profiles satisfy the reviewed expectations: nine
complete normal searches, 18 reachability witnesses, 11 mutations and two temporal
assumption-removal controls. Normal results have nonempty complete state counts
and empty queues. Invariant controls report the exact named violation. The two
`Settles` controls require the actual temporal violation, no invariant violation,
one sole matching config property and a lasso/stuttering trace.

| Existing model | Profiles | Useful abstraction and source boundary | Important excluded claim |
|---|---:|---|---|
| [Durable wait handoff](../durable-wait-handoff/README.md) | 6 | One persisted wait/inbox handoff, two competing readers, one optional crash or lost reply; expected-version match/resume commits | Pending resume is an ownership abstraction, not event metadata, serializer fidelity or arbitrary failures |
| [Event versus timeout](../durable-event-timeout/README.md) | 9 | Exact wait/timer/event occurrence identity across A then successor B; winner commit and stale replay | No cause/time/payload binding, broker, arbitrary database failure or retention proof |
| [Continuation lease](../durable-continuation-lease/README.md) | 10 | One retained outbox-record lifetime, reclaimed attempt/state fencing, at most one committed append | Not arbitrary record-ID reuse after retention, all provider transactions or physical-effect uniqueness |
| [Step outcome](../durable-step-outcome/README.md) | 15 | One logical visit, two workers, attempt budgets one/two, persisted deadline, competing results/CAS and optional worker loss | Zero-backoff retry abstraction; no positive-backoff timer ownership, resumed metadata, leased execution or external-effect safety |

The models are appropriately small for those questions. A new metadata state space
is not justified for deterministic field copying. D01 needs value-level runtime,
codec and persistence assertions. If an implementation changes an atomic
consume/checkpoint/wake boundary, review its correspondence before deciding whether
an existing fragment needs a new bounded schedule. Preserve each model's literal
fairness and deadlock configuration; completed safety searches are not a general
deadlock-freedom or unbounded refinement proof. In particular, disabled deadlock
checks do not certify internal enabledness.

Six adjacent model families were inventoried without being freshly qualified here:
resource grant13, grant wake10, pool resize10, late protected release7, lease
confirmation15 and DAG child join19. They are existing foundations for the later
resource/DAG areas and shared execution boundaries, not new D00 proof credit.

## Coverage decisions by durable area

| Question | Current evidence | Decision and next action |
|---|---|---|
| Accepted envelope validation, UTC normalization, detached bytes and per-target deduplication | `DurableInboundEventNormalizer`, `DurableEventEnvelopeFingerprint`, active fixed-codec ingress/facade tests; fresh engine baseline | Existing foundation. Do not infer resumed context preservation from accepted inbox fields. |
| D01 inbound cause and original occurrence through both match writers | Inbound envelope preserves both; matched fact/pending/checkpoint have no original-cause/original-occurrence fields, mapper uses MatchedAt | Missing value-preservation coverage; source-demonstrated loss. Add independent red regressions before repair. |
| D01 structural/dynamic typed binding after replacement | Active StepContext durability tests preserve payload and first-step visibility; structural descriptors come from the plan, dynamic step instruction has no authored descriptor | Partial. Add compatible-shape wrong-type rejection and cold-process dynamic coverage, with a blocking recovery-format decision. |
| D01 exact consumption before positive retry backoff | Immediate retry passes consumed IDs through DurableYield; positive backoff uses ScheduleTimer without those IDs after clearing the fiber reference | Source risk, not reproduced by a new D00 test. Assert journal and pending checkpoint state before timer firing in D01. |
| D02 match/timeout/handoff authority | Six+9 fresh model profiles, current callback recovery and four shared event-timeout schedules in the fresh in-memory certification suite | Existing bounded/current InMemory foundation; current DB restart/ownership evidence still needs case-entry review. Metadata is outside those models. |
| D03 continuation claim, stale owner and terminal replay | Ten fresh model profiles and compiled/current InMemory provider fencing schedules | Existing foundation; distinguish outbox attempt, workflow position and physical dispatch; keep provider-specific qualification separate. |
| D04 attempt identity and timeout/result authority | Fifteen fresh profiles, active deadline-winner/failure tests, explicit real-provider restart sources | Existing foundation with exclusions. Admission can precede throttle/body entry; expired-before-entry and entered-body retry need separate semantics. No exact physical-effect claim. |
| D05 coherent replay/checkpoint/publication | Active coherent-load and publish tests, commit materializer/processor, codec roundtrips | Partial at current seams. Publish's own-event-as-cause assertion does not prove preservation of the inbound event's original cause. |
| D06 cancellation, termination and recovery obligations | Active lifecycle/coherent-load cancellation tests; compiled hosted recovery and protected-lease suites | Partial. Explicit process/DB cases are not part of D00's executed baseline. Quarantine/resource semantics remain separately owned. |
| D07 exact CI discovery and evidence gates | Seven parsed workflow files; dedicated wait/lease/event-timeout, step-outcome and resource/DAG jobs, broad main CI | Existing routing and runners, not a new hosted result. Generalize exact profile/discovery validation deliberately; temporal controls and runtime ClassData expansion differ from the ephemeral-only registry. |

## Active owning OpenSpec changes

The captured active-change list has 21 entries; it is an index, not an ownership
decision. These actual deltas establish the relevant current owners at this cut:

| Active change | Owning or adjacent requirement | How D01 uses it |
|---|---|---|
| `reshape-developer-facing-interfaces` | [Steps execute against typed business state](../../../openspec/changes/reshape-developer-facing-interfaces/specs/workflow-contracts/spec.md), including original causal/occurrence metadata and typed materialization; [wait identity and compatible descriptor](../../../openspec/changes/reshape-developer-facing-interfaces/specs/event-routing-and-waits/spec.md) | Primary existing D01 contract owner. Checked [task7.25](../../../openspec/changes/reshape-developer-facing-interfaces/tasks.md) records descriptor-based structural/dynamic waits and fixed-codec compatibility. Its checked state does not prove the missing D01 schedules. G1/G2 must reconcile this owner before adding a contract or public registration surface. |
| `repair-runtime-correctness` | [Durable runtime](../../../openspec/changes/repair-runtime-correctness/specs/durable-runtime/spec.md), [persistence/outbox](../../../openspec/changes/repair-runtime-correctness/specs/durable-persistence-and-outbox/spec.md) and [shared contracts](../../../openspec/changes/repair-runtime-correctness/specs/workflow-contracts/spec.md) | Existing coherent state/handoff and shared execution foundation. Review affected boundaries; do not treat its completed repair as metadata-value coverage. |
| `repair-ephemeral-continuation-commit-boundaries` | [Ephemeral continuation ownership](../../../openspec/changes/repair-ephemeral-continuation-commit-boundaries/specs/ephemeral-continuation-ownership/spec.md) and immutable E06 amendment/reviews | Adjacent completed E06 work, including the shared nullable property. It does not authorize or establish durable pending-resume persistence/descriptor recovery. Preserve its history. |
| `retain-first-usable-dag-wake` | [Addressed DAG observer wakes](../../../openspec/changes/retain-first-usable-dag-wake/specs/durable-persistence-and-outbox/spec.md) | Incoming provider baseline and separate DAG semantics; preserve its source/provenance and qualification identity, without crediting it to D01 metadata. |

Canonical requirements remain the product contract; delta/task status is neither
execution evidence nor permission to reopen completed history. If the existing
contract can be repaired without a semantic change, keep that conformance scope.
If G1/G2 changes public/persisted compatibility or introduces a registration
contract, use a focused, independently reviewed amendment/proposal and synchronize
its approved normative changes before implementation. Later D02–D07 entries must
refresh their actual source and owning deltas rather than infer ownership from
this list alone.

## D01 source trace and gaps

The source names below are tied to the frozen baseline rather than presumed
current on a later master. Recheck them at D01 entry.

1. [Inbound normalization](../../../src/OrcaCore.Engine.Durable/Execution/DurableInboundEventNormalizer.cs)
   retains `CausationEventId`, UTC `OccurredAt` and detached payload bytes.
2. [Both match writers](../../../src/OrcaCore.Engine.Durable/Aggregates/DurableWaitTimerCommandHandler.cs)
   set `WorkflowWaitMatchedEvent.OccurredAt` from command RequestedAt, which callers
   derive from the host clock. Buffered registration and active-wait delivery are
   separate writers. Original occurrence and cause are not copied into the match.
3. [WorkflowWaitMatchedEvent](../../../src/OrcaCore.Runtime.Protocol/Durable/WorkflowEvent.cs),
   [DurablePendingResume](../../../src/OrcaCore.Engine.Durable/Aggregates/DurableAggregateModels.cs)
   and [CheckpointPendingResume](../../../src/OrcaCore.Provider.Abstractions/ProviderCommitContracts.cs)
   lack original-cause/occurrence fields. [Wait state](../../../src/OrcaCore.Engine.Durable/Aggregates/DurableWaitState.cs)
   assigns pending MatchedAt from the fact's occurrence and emits it in checkpoints.
4. [TakeResumedEvent](../../../src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.Utilities.cs)
   sends MatchedAt to the [five-argument factory](../../../src/OrcaCore.Engine.Durable/Driver/StepContextContracts.cs),
   whose envelope constructor supplies null causation. Replacing just that call
   cannot recover data that was not persisted.
5. A structural wait can recover its descriptor from its compiled instruction.
   A step returning a dynamic wait has no such instruction descriptor; fallback
   constructs an untyped name/version contract. [GetPayload](../../../src/OrcaCore.Abstractions/Events/EventEnvelope.cs)
   checks the bound payload type only when one is present. A correct-payload test
   does not detect permissive access using another JSON-compatible type.
6. [Retry handling](../../../src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.cs)
   clears ResumeFromWaitId for both retry branches; only the immediate-retry yield
   passes ConsumedResumeWaitIds. Positive backoff must be tested at the timer commit,
   including reloaded pending state and one consumption fact, not just retry context.

The existing `ResumedEventPayload_IsDetachedAcrossCheckpointAndVisibleOnlyToFirstStep`
asserts detached typed value/one-use across a replacement runtime over the same
real InMemory provider. It does not assert cause/original time or cold process
descriptor recovery. The version test checks exact version2 through wait/checkpoint.
`Publish_AfterWaitCarriesTheConsumedInboundEventAsCausation` submits null original
cause and asserts outbound causation equals the consumed event's own ID. These
are distinct, valid partial claims. `DurableTestStore` wraps public InMemory
provider ports; it is not a disk/database process-restart qualification.

Kernel-driven matched commands have no inbound envelope and retain their explicit
registered-wait fallback. No supported external-job schedule is inferred from the
handler's historical comment. An attempt can also expire after durable admission
but before any business invocation; D01's primary handover fixtures disable that
deadline and keep this D04 policy boundary explicit.

## CI, evidence and resume

The wait workflow runs the first three model families plus selected executable
recovery, InMemory event-timeout and continuation-lease tests. Step-outcome CI has
its separate model and explicit provider-process runner with exact XML checks.
Main CI builds all projects and runs broader suites. Its guard lane uses
`Disposition=Infrastructure` after packing the fixed standard feed. None of these
configuration facts establishes a fresh hosted result. Some database/process
tests require explicit invocation; discovery alone does not execute them.

The [machine record](D00-evidence.json) retains all eight Compile/discovery sets,
native commands/exits, exact test names, 40 profile results, literal configs,
seven workflow inventories and tool/strict-validation records. The [archive](evidence/2026-11-27-D00.zip)
has 792 reopened entries /2,036,477 bytes, SHA-256
`a488dbe145bcedd07a7a5f4c9b138bb25c01f889cfb792c1817f189ddc6d77e5`.
Qualification used Windows x64, SDK10.0.403, pinned TLCv1.7.4/Temurin21.0.9+10.
All 37 strict OpenSpec items passed. Docker reported ready (29.9.3), but no fresh
container or hosted run was performed or credited.

Two initial collector assumptions were corrected: Core discovery is not identical
to runtime ClassData expansion, and the ephemeral invariant-only counterexample
validator does not accept a temporal assumption trace. Final build/discovery,
runtime and four-suite model runs were independently recorded afterward; the
diagnostic attempts receive no additional proof credit. No maintained runtime,
test, model, bound, workflow or normative requirement was changed in D00.

To resume: read the D01 design and final review, fetch master, inspect incoming
changes to every mapped source/requirement/serializer/provider boundary, and merge
at a coherent checkpoint. Revisit affected evidence before implementation. Check
master before review/commit and at least every30minutes during longer work. D00
closes inventory and test planning; D01–D07 remain implementation tasks for later
authorization. The descriptor/persistence design gates in D01 precede source edits.
