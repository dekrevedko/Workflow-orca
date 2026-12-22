# 13. First-Release Phasing and Remaining Questions

Status: revised 2026-07-19 for the greenfield first-release baseline in document 17 and its
normative C# declaration companion.

## 13.1 Recommended delivery slices

These implementation slices share one compatibility baseline. Delete superseded provisional
APIs and rewrite their tests. Retain no aliases, obsolete tombstones or placeholder members.
See the [release history](../../README.md#current-status) for the published packages and the
status of the current source.

### Slice 0 — Contract and executable guard alignment

- Make document 17, canonical requirements, coordinated OpenSpec changes, and implementation
  tasks describe one staged typed API.
- Retarget compile/reflection guards away from `WaitLong`, `Yield`, point/fiber-lifetime
  acquisition, `RunExternalJob`, public child nodes, saga, and raw-string identities.
- Prove positive/negative selected-mode surfaces, exact strong values, nested-builder
  availability, structural fingerprints plus opaque-code version-bump guards, fixed codec, and
  expected-red counts before product work.
- Gate: AC-008/016…026, AC-303, AC-526, and strict OpenSpec validation.

### Slice 1 — Typed workflow core in both modes

- Staged `Init<TInput>` -> body -> `End`/`End<TOutput>` construction; fixed optional outcome
  metadata; named DI-created steps in both modes and lambda steps in ephemeral only.
- Root `If`/`While`, nested `If`, `Wait`, `Delay`, exact max-attempt/fixed-delay retry, per-attempt
  `WithStepTimeout`, and whole-workflow `CompleteWithin`.
- Stable `StepOperationId`/`AttemptNumber`, serialized instance execution, durable pre-wait event
  ownership, global event identity, stable fanout membership, and runtime-owned execution quanta.
- Fixed `orcacore-json-v1`, codec-detached attempt state/`ReplaceState`, the closed
  [five-route ingress union](../../src/OrcaCore.Abstractions/Events/WorkflowInboundEvent.cs),
  unique active-wait registration, and signal-stream loop semantics.
- Durable streams/checkpoints/projections, cold-capable ordinary waits, restart-safe
  continuation, version/structural-fingerprint binding, typed output, exact v1 instance handles,
  and deadline-preserving continue-as-new.
- Gate: applicable AC-0xx/1xx/3xx plus DR-AC criteria updated by document 16.

### Slice 2 — All-terminal composition and governance

- Fixed root `Parallel(...).WhenAll`/`WhenAllOutcomes` in both modes, with isolated state,
  typed ordered results/outcomes, and one replacement-state merge.
- Bounded root `ForEach(...).WhenAll*` in both modes; durable item snapshot/order/recovery;
  lower-of node/host admission.
- Host-owned `MaxConcurrentExecutionPathsPerInstance`, ephemeral transient pools, and exact
  scoped durable `AcquireResources` with ancestry defense, quarantine, reconciliation, and
  trusted provider-neutral stop confirmation.
- Gate: AC-2xx, AC-518…529, AC-601…605, and provider certification for exact lease accounting.

### Slice 3 — Typed DAG and scheduler proof

- Separate `OrcaCore.Dag` package: immutable typed run input, resultful/resultless typed durable
  workflow refs, direct-dependency output mapping, cycle/type validation, structural fingerprint,
  and complete snapshots/statuses/cancellation. V1 makes no DAG visualization promise.
- Internal child instance per node, runtime-owned ready progression, stable failure closure,
  lineage/output inspection, and host `MaxConcurrentNodes`.
- Separate companion scheduler/integration application in the same solution. It uses ordinary
  typed durable steps for bounded idempotent Kubernetes `batch/v1 Job` create-or-observe,
  ordinary `Wait` for normalized watcher events, and generic lease stop-proof recovery.
- Gate: AC-606…614 and every JS-AC criterion in document 14, including a host-replacement and
  ambiguous-submit/stop reconciliation journey.

### Slice 4 — First-release hardening and review

- Every shipped persistence/transport provider passes the reusable certification suite.
- Hosting, samples, management, retention, security review, performance targets, telemetry,
  migration/version guidance, package dependency tests, and documentation examples are green.
- Review is scoped first to corrected Phase 0 guards, then to the complete v1 public surface;
  dated review artifacts remain immutable and new findings go in a new dated document.
- Gate: all non-deferred acceptance criteria, strict OpenSpec validation, full repository test
  lanes, and a review verdict permitting release.

## 13.2 Open questions to resolve during implementation

No unresolved question below may silently alter the approved v1 public authoring signatures or
semantics. Any such change requires an explicit document-17/OpenSpec amendment first.

1. **Durable history retention depth** — providers must preserve every fact required for active
   recovery, audit, output, lease safety, and the configured inspection window; the exact
   archival duration remains host/provider policy.
2. **Provider emulation** — relational providers may emulate append/expected-version semantics
   if PR-020/021 and the full certification suite hold; physical schema is not public API.
3. **Eviction strategy** — idle timeout, LRU-like pressure eviction, or hybrid may vary while
   MG-050 safety and cold-capable durable `Wait` remain invariant.
4. **Lifecycle telemetry durability split** — exactly which nonterminal diagnostic events are
   best-effort versus durable remains a hosting/observability decision; terminal facts and
   required audit/lease events remain durable.
5. **Completion wait implementation detail** — workflow output subscribes before its first authoritative output read.
   A pending DAG waiter joins the host's observation at its version or subscribes and rechecks under MG-005. Caller cancellation is local. Pending durable workflow output uses the
   bounded recheck in MG-003. Ephemeral output and DAG terminal waits use notifications
   without polling.

## 13.3 Normative first-release decisions

- **One workflow semantic kind, two execution modes.** Saga is deferred; ephemeral and durable
  workflow builders share business meaning and differ in guarantees.
- **Typed staged construction.** `Init` owns input-to-state creation; successful `End` atomically
  commits typed output plus optional fixed outcome. Dynamic classification belongs in output.
- **Immutable identity/version.** `DefinitionId` and positive `DefinitionVersion` are validated
  immutable reference values. One identity/version binds one structural fingerprint; opaque code
  changes require a new version and are not falsely detected by hashing delegates.
- **Fixed payload codec and detached attempts.** `orcacore-json-v1` is nonreplaceable in v1.
  Every attempt receives a codec-detached copy; only the winning success commits, and immutable/
  value state uses `ReplaceState`.
- **One public wait concept.** Ordinary durable `Wait` is restart-safe and cold-capable under
  host residency policy. `WaitLong` is removed. Dynamic `StepResult.WaitForEvent` remains only
  for post-step selection.
- **No author yield.** Runtime quanta/checkpoint scheduling own fairness; `Yield` is removed.
- **All-terminal joins.** `WhenAll` succeeds only when all succeed;
  `WhenAllOutcomes` exposes ordered typed success/failure outcomes. Neither automatically cancels
  a sibling; ancestor cancellation/termination/deadline suppresses merge. `WhenFirst` is deferred.
- **Bounded dynamic fanout.** Root `ForEach` ships in both modes with finite item snapshot,
  stable index order, explicit max items, optional node concurrency, and durable recovery.
- **Nesting.** Of the conditional/loop/fanout operators, only `If` nests; `Parallel`, `While`,
  and `ForEach` are root-sequence only.
- **Host-owned concurrency.** Authors cannot raise
  `MaxConcurrentExecutionPathsPerInstance`; `ForEach` takes the lower host/node limit. DAG
  `MaxConcurrentNodes` is separate.
- **Scoped-only durable leasing.** Non-empty atomic `AcquireResources(request, body)` holds only
  for its lexical body, has no author TTL/renewal/holder ID, permits sequential/loop-iteration
  scopes and independent root-fanout branch/item scopes, forbids active ancestor/descendant
  acquisition, exposes no fanout from its leased body, and quarantines ambiguous protected work
  until generic trusted stop/fence proof.
- **Two timeout levels.** `WithStepTimeout` bounds one attempt; `CompleteWithin` is anchored at
  workflow start and survives `ContinueAsNew`. Runtime orchestration is not a Polly policy.
- **Stable external-effect identity.** One `StepOperationId` survives a logical step visit's
  retries/replay; attempt number is diagnostic. OrcaCore does not claim exactly-once external
  API effects.
- **DAG is separate but v1.** `OrcaCore.Dag` plans typed graphs; each executable node is one
  durable child workflow instance driven through an internal protocol, not public child nodes.
  Nodes may be resultful or resultless; statuses, snapshots, order, failure mapping, and
  cancellation are closed contracts.
- **V1 management stays instance-scoped.** Typed handles expose snapshot/root state/output,
  cancellation request, and termination; events use instance/correlation routes. Bulk fluent
  management, pause/resume, failed-instance retry, history query, archive, and purge are deferred.
- **Role-based hosting.** Ephemeral engine, durable engine, callback-only durable ingress,
  dev/test in-memory durable provider, PostgreSQL production provider, experimental SQL Server
  provider, and DAG hosting have distinct entry points/options; there is no catch-all mode selector
  or serializer hook.
- **Integration direction is outward.** Kubernetes, AWS, jobs, watchers, reconcilers, and their
  SDKs belong to a separate companion project. No OrcaCore package depends on them; `OrcaCore`
  is the primary contracts/authoring package, not a meta-package.

The later ephemeral shutdown contract (MG-066–069, PR-041, NF-032, OB-027,
AC-543–554) adds host Closed/drain and Stopping/join with explicit DI ownership.
Contract checkpoint 3c8d33c and approval 4bd7c3e authorize this canonical transition
including the F2 correction; canonical review and all source/consumer tasks remain
pending. It adds no deferred workflow management command. The §13.4 registry below
is unchanged. Issue #1 retention archival and every affected active-path/provenance
pin belong to a separate later maintenance target, not this transition.

## 13.4 Future-capability registry

This section is the **future-capability registry** named and cross-referenced by the canonical
OpenSpec `developer-facing-surface` and `saga-orchestration` capabilities. OpenSpec defines the
absence and re-entry obligation; the deferred-capability table is the human-readable inventory of
future work and the questions a future amendment must close. Removed concepts are recorded in a
separate subsection so their names stay searchable without misclassifying them as future promises.

### Durable resume metadata source and upgrade boundary

At the D00 baseline80bb8234 the shared public CausationEventId getter exists, but
the durable factory supplies null and uses matched fact time as occurrence.
This is a visible source conformance gap, not a deferred public API promise.
The repair and its exact current qualification are tracked by
`repair-durable-resume-metadata` (DR-062–065, AC-643–646); canonical synchronization
alone does not establish implementation or hosted/release approval.

The candidate adds optional original metadata on persisted matched/pending DTOs
and an awaited nominal payload verifier on the exact owned wait obligation.
Strict materialization cannot recover a trustworthy type for legacy dynamic
active/pending waits that lack proof: drain them with the compatible old build or
qualify a separate migration before upgrade. Original missing cause/time falls
back to null/stored match time. Explicit name/version wire identity remains
stable, but old nominal payload bindings are not silently reinterpreted after a
CLR/assembly identity change. Mixed readers/writers, rolling upgrades, arbitrary
load contexts and native/provider/release claims require their own evidence.
This adds no deferred registry member or public registration API.

### Deferred capabilities

Automatic ephemeral terminal retention is admitted by the issue #1 contract and is outside
this deferred destructive-command set. MG-054–058 and doc 17 specify its host option, accepted
instance/key lifetime, mandatory aborted-start cleanup even with the policy off, physical
settlement protections and expired-handle behavior. Contract/canonical approval is separate
from source/package availability: implementing and qualifying it remains gated by
`add-ephemeral-terminal-retention` tasks 3–5. Public archive/purge/history remains deferred with
the re-entry obligations below; no automatic retention option exposes those commands.

Deferred capabilities remain documented but have no v1 member, alias, tombstone, placeholder,
positive compile fixture, or implementation task that pretends the contract is approved:

| Capability | Future amendment must close |
|---|---|
| `WhenFirst` | winner/tie rule, loser fate, result/failure merge, lease/protected-work interaction |
| Saga | typed action/result API, durable compensation progression, failure/remediation, restart evidence |
| Public `RunExternalJob` | generic request/result, dispatch topology, identity, timeout/stop, report dedup, lease bracket |
| Public `RunChild`/`RunChildren` | typed mapping, group result, cancellation and failure policy |
| Nested `Parallel` | recursive scope identity, admission, merge, recovery, and lease interaction rules |
| Nested `While` | re-entry/nesting rules and compiler/runtime evidence |
| Nested `ForEach` | combined bounds, identity, admission, payload/recovery and merge rules |
| Durable lambda steps | stable delegate/capture/code-version identity |
| Definition-wide retry | reset point, retained input/state/output, attempts and terminal policy |
| Failed-instance/step management retry | new-generation identity, retained state/input, output invalidation, lineage, authorization |
| Public pause/resume | lifecycle/admission, in-flight attempt, wait/timer buffering, restart, lease interaction |
| Public archive/purge | authorization, retention/reference safety, provider certification |
| Additional durable storage providers beyond PostgreSQL and SQL Server, including DynamoDB | complete current provider-port coverage, greenfield first-create schema, restart/competing-host certification, retention/poison parity, package ownership and dependency boundaries |
| Workflow-authored `Cancel` | target, terminal outcome, descendant/lease cleanup, authorization |

Durable workflow-authored `Publish` and definition-targeted event fanout are current Section 7B
capabilities. They use the transactional workflow-event outbox and stable fanout target ownership,
respectively, and are not future-registry entries.

### Removed concepts

`WaitLong` and author `Yield` are **removed**, not deferred: their useful behavior is supplied by
durable `Wait` residency and runtime-owned quanta. Their names must disappear from public
assemblies after the refactor.

Broker-SDK-specific OrcaCore packages and the old Redis projection-only adapter are also removed,
not deferred v1 placeholders. Applications or outward companion projects adapt
`IWorkflowEventDispatcher` to RabbitMQ, ZeroMQ, or another transport. PostgreSQL and SQL Server are
the two v1 relational storage providers, with PostgreSQL the production target and SQL Server experimental. Any later storage provider re-enters only through
the registry row above and must implement the complete provider contract rather than revive one of
the provisional project shapes.

## Native publishing assessment (approved 2026-10-21)

Issue #3's optional public-consumer research is independently approved at 7639189 /
verdict baae5ad. All six SDK-default and four labelled JSON-reflection extra cells
are recorded. JIT passes every scenario on both native hosts; trimmed/AOT defaults
and extras remain unsupported, which is a valid assessment outcome. This creates
no deferred public member or support promise. Product/API/annotation/codec
remediation requires a separate reviewed amendment. Issue #1 archival and Core
work-lane consolidation remain separate maintenance.

## Issue #13 native support transition (2026-10-24)

User-approved corrected checkpoint d8c55f3 / review-only child 25fa36c qualify
this source's bounded public ephemeral recipe. Native run 40762764617 passed
self-contained JIT, full trimming and Native AOT on Windows Server 2025 win-x64
and Ubuntu 24.04 linux-x64. Status: **source-qualified; release pending**.
Released 0.1.0-preview.2 retains its unsupported trimmed/AOT assessment; no new
version is published by this approval. See [the qualified recipe](../ephemeral-native-support.md).

One coherent task-2 target owns canonical/docs reconciliation, Git-backed
contract binding, tests, source, executable baselines and six-cell native proof.
Major internal slices receive a separate review before advancing; no separate
activation target is required. Task 2 is now checkpointed and approved; its exact
Git chain and scoped source/native approval are bound for publication review.
Public/API/compile/package baselines moved with source. The corrected source is
checkpointed; its publication binding/PR material has a separate review, and
push/PR/release/merge need later authority.
The temporary validation-branch push authorization does not authorize publication.
Publication/PR/merge/issue closure remain later gates; no squash. Issue #1
archival and Core work-lane consolidation remain separate maintenance work.

The 2026-10-25 minimal converter catalogue amendment was applied in task 2.2: only accessibility of the existing sealed factory changed, with matching declaration/API/compile/package baselines. Task 2 is checkpointed at 8566986 / 1ad2a59. The later codec corrections are approved at d8c55f3 / review-only child 25fa36c, after six-cell native requalification. The API amendment alone did not grant that later approval.

The approved 2026-10-26 throttle annotation adds only
DynamicallyAccessedMembers(Interfaces) to StepExecutionThrottle.For<TStep>'s
existing generic parameter. NS-09a requires preserved validation/order/identity
for valid/inherited/invalid steps and capacities, and removal of IL2090 in trim
and AOT. It grants no package-wide badge or native-host qualification.

### Approved 2026-10-27 public-consumer boundary

NS-10 follows the bounded public recipe approved in the adjacent amendment:
typed inbound value construction/materialization, typed StepResult.WaitForEvent
parking and physical cancellation/join, timers/retries, transient-pool grants,
root Parallel and bounded ForEach. The public ephemeral closure exports neither
live event ingress/resumption nor outgoing Publish. These receive no native
credit. Existing internal event regressions remain required, without substituting
for public-package execution. NS-07/08/11 prove public value rejection and
retained-instance state; they make no public delivery claim. Every original
AOT-01 through AOT-16 assertion, NS group and mandatory subcase remains required.
A future ingress/publish capability requires its own reviewed public contract.
This is an explicit qualification-scope adjustment, not the old full event
requirement passing. Source/public API and the fixed codec are unchanged.

## Issue #16 contract-to-source status (2026-11-01)

The 26-path contract is approved and checkpointed at 0cae922, exact tree cf054886,
with external verdict-only child 7697c79. Task 2.1 prepares canonical/numbered docs,
the normative declaration companion and a Git-bound source-pending registry,
including external F1 and the P3 clarifications. It remains uncommitted for review.
WorkflowFailure.ExceptionType and WaitForSettlementAsync are **implementation
pending** and are absent from released preview.3 and current runtime baselines.
Source cannot start before the independently approved canonical checkpoint.
No new management command, option, provider, friend, durable live exception or
unjoined-process guarantee is introduced; all existing deferred entries remain.
The existing preview.3 release/native evidence is unchanged. Task 3 owns behavior-
first source, codec/baselines, stored durable-byte witnesses, package consumer,
six native cells, full lanes and ReSharper. Push/PR/merge/release remain later gates.

## Instance ownership scope

CR-040 and DU-060 select fenced instance execution in the durable lane host. The Orleans
host remains optional. Cross-host ephemeral recovery, arbitrary user-code preemption,
live schema migration and exactly-once external effects remain outside this contract.
Qualification and support decisions are separate from contract adoption.
