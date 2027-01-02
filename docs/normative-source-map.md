# Normative source map

**Purpose.** Name every documentation source, state whether it is normative, and link the two
normative trees to each other. Two independent consistency failures on 2026-07-31 were both caused
by nothing structurally connecting these sources — see
[the consistency record](review/developer-facing-interface-cross-capability-consistency-record-2026-07-31.md).

**Audience.** Humans and agents. The rules an agent must follow are in
[`CLAUDE.md`](../CLAUDE.md); this file is the map they refer to.

---

## 1. The two normative trees

| Tree | Role | Shape | How it changes |
|---|---|---|---|
| [`docs/specs/`](specs/README.md) | **WHAT** — product requirements + acceptance criteria | Hand-maintained prose; requirement IDs (`CR`/`EV`/`DU`/…) and `AC-` entries | Edited directly, under a change's gate task |
| [`openspec/specs/`](../openspec/specs) | **WHAT** — capability specs in `SHALL`/scenario form | **Derived artifact** | Delta in `openspec/changes/<id>/specs/` → approval → canonical sync; archive when the whole change is complete |

A third tree is binding but not a requirements source:

| Tree | Role |
|---|---|
| [`docs/implementation/`](implementation/README.md) | **HOW** — stack decisions, conventions, TDD discipline |

**Neither normative tree is authoritative alone.** `docs/review/README.md` judges code against both.
On 2026-07-31 they disagreed on four semantics and `docs/specs/` held the correct answer, so
"OpenSpec is downstream, therefore more current" is a false assumption — being downstream made the
gap invisible, not smaller.

**Precedence when they disagree:** the approved change proposal that introduced the semantics wins.
Do not silently prefer either tree; find the owning proposal or amendment and reconcile both. If no
approved change covers it, that is itself the finding.

---

## 2. Crosswalk — OpenSpec capability ↔ `docs/specs`

Verified 2026-08-01. The table names each capability's **primary owner**, not an exhaustive
occurrence allowlist. When changing either side, check the listed owners and then run a reverse
occurrence sweep across every active numbered spec and matrix/compile-shaped contract. Every hit
must be classified as an owning rule, a cross-capability dependency, or an acceptance reference;
an unclassified hit blocks synchronization.

| OpenSpec capability | Primary `docs/specs` owner | Req. prefix |
|---|---|---|
| `workflow-authoring` | `04`, `08`, `17-matrix`, `17-public-authoring-contract.cs` | `CR`, `CP` |
| `workflow-contracts` | `03`, `04`, `17-public-authoring-contract.cs` | `CR` |
| `state-driven-runtime` | `04` | `CR` |
| `structured-fiber-execution` | `04`, `08` | `CR`, `CP` |
| `event-routing-and-waits` | `05`; current cross-capability occurrences also exist in `01`, `03`, `06`, `09`, `10`, `12`, `13`, `14`, `16`, and `17-matrix` | `EV` |
| `durable-runtime` | `06`, `16` | `DU`, `DR` |
| `durable-resume-metadata` | `16` (DR-062–065), `12` (AC-643–646), `13` §13.4 | `DR`, `AC` |
| `ephemeral-continuation-ownership` | `05` (EV-022, EV-050a, EV-051), `12` (AC-639–642), `17-matrix` | `EV`, `AC` |
| `durable-persistence-and-outbox` | `06`, `10` | `DU`, `PR` |
| `management-and-querying` | `09`, `15` | `MG`, `OB` |
| `saga-orchestration` | `07` | `SG` |
| `runtime-resource-governance` | `04`, `08`, `11` | `CR`, `CP`, `NF` |
| `repository-foundation` | `10`, `11` | `PR`, `NF` |
| `quality-and-verification` | `12`, `11` | `AC`, `NF` |
| `developer-facing-surface` | `17-matrix`, `17-public-authoring-contract.cs`, `10` | `PR` |
| `event-driven-prototype` | *(none — historical)* | — |

### Requirement prefix → file

The issue #1 retention transition adds five requirements to `developer-facing-surface` and
`management-and-querying`. Their numbered owners are MG-054–058 in `09`, PR-040 in `10`, the
complete hosting-options/ownership text in `17-matrix`, and AC-533–542 in `12`; `03`/`04`
clarify instance/activation/output-wait lifetimes, NF-031 in `11` distinguishes retained-data
count from capacity, `13` retains deferred destructive commands, and OB-026 in `15` classifies
internal abort/retirement telemetry. The authoring-only `17-public-authoring-contract.cs` has
no host-option declarations and is explicitly excluded. Product source and executable public-
API/compile/package baselines remain separately gated; canonical text is not runtime evidence.

`CR`→`04` · `EV`→`05` · `DU`→`06` · `SG`→`07` · `CP`→`08` · `MG`→`09` · `PR`→`10` · `NF`→`11` ·
`AC`→`12` · `JS`→`14` · `OB`→`15` · `DR`→`16`

### Deferred vs removed — opposite documentation treatment

`developer-facing-surface` distinguishes two kinds of absence. Both are absent from v1 public
assemblies; they differ in what the **record** must say:

| Kind | Members | Documentation obligation |
|---|---|---|
| **Deferred** | `WhenFirst`, Saga, public `RunExternalJob`, public `RunChild`/`RunChildren`, nested `Parallel`/`While`/`ForEach`, durable lambda steps, definition-wide retry, management retry, pause/resume/archive/purge, authored `Cancel` | **Must stay recorded** with rationale and re-entry criteria |
| **Removed** | `WaitLong`, author `Yield` | **Must disappear** — no alias, tombstone, or placeholder |

So a deferred capability is documented *as deferred*; do not erase its mention. A removed one is
erased. Getting this backwards in either direction is a defect. Durable workflow-authored
`Publish` and definition-targeted event fanout are current Section 7B capabilities and therefore
do not belong in this deferred registry.

**The future-capability registry lives at
[`specs/13-phasing-and-open-questions.md`](specs/13-phasing-and-open-questions.md)
§13.4 "Future-capability registry".** Its deferred-capability table records every future promise and
the questions a reviewed re-entry amendment must close; its separate removed-concepts subsection
keeps retired names searchable without presenting them as future work. Canonical OpenSpec and its
active owning deltas cite this exact path and section name. Harmonization task `6.6` owns that shared
name and cross-reference; reshape task `9.6` owns the registry's final membership.

### Known asymmetries

- **`OB` (observability, file `15`) has no dedicated OpenSpec capability.** It is partially covered
  by `management-and-querying` and `repository-foundation`. Either create the capability or record
  the split deliberately; today it is neither.
- **`JS` (file `14`) is a driving scenario, not a capability.** It intentionally has no counterpart.
- **`13-phasing-and-open-questions.md` and `18-semantic-appendix.md` carry no requirement IDs.**
  `18` is explicitly non-normative.
- **`17-public-authoring-contract.cs` is the compile/reflection guard baseline** (reshape proposal
  item 34). The 2026-07-28 amendment did not amend it, but the later approved Section 7B change did;
  the current companion and exact API baselines include the shipped durable ingress and publish
  surface.

---

Issue #2 shutdown adds six blocks (surface 2, management 4), with MG-066–069 in 09,
PR-041 in 10, NF-032 in 11, OB-027 in 15 and AC-543–554 in 12. Docs 03/04/05 define
Closed/drain, initialized-start acceptance and Stopping-only cancellation; doc 17
owns the exact seven declarations, namespace/assembly and operation/error table.
The authoring-only declaration companion has no hosting additions and is explicitly
excluded; executable API/compile/package baselines remain unchanged until source.
The transition ledger resolves each of 120 base occurrences individually and covers
all 61 files, including zero-hit owners. Contract approval is 3c8d33c / 4bd7c3e; the
F2 transition and later source remain separately reviewed. Issue #1's completed
change archival and path/provenance refreeze belong to a later maintenance target.

## 3. Document status

Every file under `docs/` is exactly one of these.

| Status | Meaning | Consistency obligation | Location |
|---|---|---|---|
| **NORMATIVE** | Defines required behavior | Must match the approved contract | active dir |
| **BINDING** | Defines how work is done | Must match the approved contract | active dir |
| **GUIDE** | Explains current behavior to developers | Must match; may be less complete | active dir |
| **RECORD** | Dated evidence of a review or decision | **Frozen.** Never edit to match a later contract | `review/` |
| **HISTORICAL** | Superseded; preserved for provenance | **None** | **`archive/` only** |

**Historical documentation is separated physically, not by banner.** Superseded material moves to
[`archive/`](archive/README.md) with `git mv`. A banner in an active directory is not sufficient:
an agent grepping for a removed term cannot distinguish a live requirement from a historical design
proposal, and **unlabelled history is indistinguishable from stale truth**. Physical separation makes
the distinction greppable — exclude `docs/archive/` and the noise is gone.

### Classification snapshot (task 8.1 base, 2026-09-23)

The file counts below describe the committed task 8.1 base, not a live cardinality rule. Recount
the two immutable-history directories when preparing a later checkpoint; new dated records do not
change their classification.

| Area | Files | Status | Notes |
|---|---|---|---|
| `specs/` except `18-semantic-appendix.md` | 19 | NORMATIVE | Requirements package, including its reading guide and declaration companion |
| `specs/18-semantic-appendix.md` | 1 | GUIDE | Published non-normative review and verification aid; creates no new promise |
| `implementation/` | 9 | BINDING | Stack decisions, conventions, TDD discipline, task protocol, active refactor plan |
| `review/` | 269 | RECORD | Dated verdicts and manifests; frozen provenance |
| `observability/` | 2 | GUIDE | |
| `orleans-engine/` | 1 | PLANNED | Clean future-hosting boundary; implementation requires a new approved change |
| root `*.md` | 11 | GUIDE | `README`, `production-readiness`, `project-technical-overview`, this map, current engine guides |
| `archive/` | 200 | HISTORICAL | Root `README` 1, `implementation-phases/` 109, `architecture/` 24, `requirements/` 13, `plans/` 40, `research/` 7, `durable/` 5, `reviews/` 1 |

The directory migrations below were archived on 2026-07-31 with `git mv` so
`git log --follow` still works. On 2026-08-01 the historical Phase-0 kickoff, pre-v1 ephemeral
guide/diagrams, dated durable driver status/audit, superseded end-to-end plan, and the superseded
25-file Orleans plan were also moved into `archive/plans/` while current ephemeral guides, a
gate-oriented end-to-end plan, and a clean Orleans boundary note were authored at their active
paths. The archive's own `README.md` is an index created in place, not a moved historical file.

| Moved | Why |
|---|---|
| `architecture/` → `archive/architecture/` | Its own README declared the directory "not the first-release approval baseline"; `specs/README.md` provenance names 12 of its files as superseded; the rest are March–April 2026 and cite removed types |
| `requirements/` → `archive/requirements/` | Self-declared "Historical Requirements Tree" |
| `plans/` → `archive/plans/` | README declared the directory historical |
| `research/` → `archive/research/` | Prior-art studies, 2026-03 |
| `reviews/` → `archive/reviews/` | One file from 2026-03-17; name collided with `review/` |
| `durable/` → `archive/durable/` | All five files "Saved on 2026-03-16" |
| `implementation/phases/` → `archive/implementation-phases/` | 109 files its own README declares historical; includes task docs for removed/deferred `WaitLong`, `RunExternalJob`, and Saga. The OpenSpec task graphs are the active checklists. |

The dated durable driver audit/status, superseded pre-v1 ephemeral guide/diagrams, and superseded
Orleans task plan now live under `archive/plans/`. Their active-path replacements, where present,
describe only the selected v1 contract.

---

## 4. Where the gates failed

Both 2026-07-31 failures were the same defect: **a synchronization step that runs once, at a fixed
point, and silently ignores anything approved later or not named in its own inputs.**

| Gate | Scope | Missed |
|---|---|---|
| `10.14` canonical sync | "every approved **delta**" | 3 capabilities that had no delta |
| `x.0` amendment gates | applied **before** each section starts | an amendment approved after every gate closed |

The structural fix is in `CLAUDE.md`: a sync gate must enumerate its **targets** (every capability,
every mapped file in §2), never only its own inputs.

## Native publishing assessment (approved 2026-10-21)

The four approved issue #3 quality-and-verification additions map to NF-033 in 11
and AC-555–562 in 12. Cross-capability owners 10/13/17 retain fixed-codec, DI and
no-new-API rules; the declaration companion and all product/baseline inputs remain
unchanged. Contract: eea51c9 / dbd829e. Assessment/canonical checkpoint: 7639189;
independent verdict: baae5ad. The approval binding resolves both chains through Git
and keeps product-source approval null because no product amendment was made.

All six SDK-default cells and four labelled JSON-reflection extras have native
records. JIT passes 16/16 on each host; all trimmed/AOT defaults/extras are
unsupported. The four canonical blocks remain byte-equal to the F1-clarified deltas.

## Issue #13 native support contract transition (2026-10-24)

Contract 6122025 / verdict 10aec46 bind the exact 29-path tree 2b981a6. Seven
canonical additions are appended byte-for-byte from the approved R1 deltas:

| Canonical owner | Added blocks | Numbered/source owners |
|---|---:|---|
| workflow-contracts | 2 | 03/10/17, NF-034, AC-568–570; generated metadata and early errors |
| developer-facing-surface | 2 | 03/10/17, NF-034, AC-563–567/574; API, seal and ownership |
| structured-fiber-execution | 1 | 04/17, NF-034, AC-571–573; statically closed execution |
| quality-and-verification | 2 | 11/12/13/17, NF-034, AC-563–574; six native support cells |

The R1 mode-specific F1 admission exception is explicit; fixed bytes and legacy
acceptance remain unchanged. Nine mandatory R1 subcases stay within the twelve
NS groups. The source/API declaration and executable baselines are queued with
source task 2.2, avoiding a baseline-only advance. The process registry binds
actual contract commits/verdict bytes through Git and keeps source/native
approval unset. Existing issue #3 native research and released-version results
remain immutable history, not support credit for this implementation.

Issue #13 converter catalogue amendment (2026-10-25): developer-facing-surface, workflow-contracts and quality-and-verification retain their exact requirement identities and gain the approved factory catalogue/scenarios. Docs 03/10/11/12/13/17, the declaration companion, API/compile/package owners and task-2.2 registry/guards reproduce that amendment. AC-564 maps NS-02d; AC-568 maps NS-06g–h. The dated R1 protocol and all original assertions remain unchanged.

## Issue #16 transition routing (2026-11-01; implementation pending)

The approved contract checkpoint 0cae922, tree cf054886, and external verdict child
7697c79 own twelve synchronized blocks: developer-facing-surface (2),
management-and-querying (6), workflow-contracts (2), structured-fiber-execution (1)
and quality-and-verification (1). The transition keeps canonical/source approval
unset until its named review and supplies no product-source evidence.

CR-014/014a/016 in 04 own elected originals, diagnostic type text, legacy/v2 bytes
and logical-vs-physical waits. MG-070/071 in 09 own receipts, detached/live exception
boundaries and Closed/Stopping/Completed/disposal exceptions; 03 defines the terms,
CP-033 in 08 preserves ownership and durable failure bytes, PR-042 in 10 owns the
exact two-member/package/no-provider boundary, NF-035 in 11 owns qualification,
AC-619–638 in 12 map FS-01–20, 13 tracks pending status, and OB-082 in 15 classifies
diagnostics. Doc 17's matrix and declaration companion change here; real assembly
API/compile/package baselines remain task 3. Guides/README/package docs mark the
members implementation pending. Every active numbered/matrix/declaration and
canonical/delta reverse occurrence is classified in the adjacent task-2.1 ledger;
historical approved artifacts remain unchanged. This adds no destructive command,
friend, serializer hook, durable type capture or unjoined-process guarantee.

## Local execution and DAG recovery

| Adopted changes | Capability | Requirements | Acceptance |
|---|---|---|---|
| [Local continuation decisions, fair admission and advisory wake-ups](../openspec/changes/unify-durable-continuation-scheduling/artifacts/contract.md) | `durable-runtime` | DU-085 in 06, DR-083–084 in 16 and ownership in 17 | AC-676–678 in 12 |
| [DAG history and isolated repair](../openspec/changes/rebuild-dag-run-projections/artifacts/contract.md) | `durable-persistence-and-outbox` | DU-086 in 06, PR-083 in 10 and typed DAG planning in 17 | AC-679–681 in 12 |

These additions preserve CR-040–044, CP-001 and the public declaration companion. The [synchronization inventory](../openspec/changes/unify-durable-continuation-scheduling/artifacts/sync-openspec-provenance-2026-12-21.md) distinguishes adoption from implementation and qualification.

## Durable continuation grouping and host policy

The [grouping](../openspec/changes/bound-durable-continuation-grouping/artifacts/contract.md) and [operating policy](../openspec/changes/configure-durable-host-policies/artifacts/contract.md) amendments share this [adoption record](../openspec/changes/configure-durable-host-policies/artifacts/sync-openspec-provenance-2026-12-21.md). Document 17 §17.4 owns the typed worker declarations. The authoring-only companion has no host configuration. The timing rules in 11 retain independent ownership bounds.

| Requirement | Capability | Numbered sources | Acceptance |
|---|---|---|---|
| Durable hosts configure bounded continuation grouping through typed options | developer-facing-surface | PR-085, 17 §17.4, DR-051 | AC-682 |
| Durable continuation visits bound workers and additional records separately | durable-runtime | DU-087, DR-084–085 | AC-683, AC-686 |
| One continuation visit preserves each attempt and its durable outcome | durable-runtime | DU-087, DR-086 | AC-683, AC-685 |
| Durable providers claim bounded groups of eligible continuations atomically | durable-persistence-and-outbox | DU-081, DU-087, PR-084 | AC-684–686 |
| Grouped continuation selection is explicitly negotiated and isolated | durable-persistence-and-outbox | PR-084, DR-085–086 | AC-684–685 |
| Durable worker registration freezes one complete operating policy | developer-facing-surface | PR-086, 17 §17.4 | AC-687 |
| Durable hosts schedule discovery and stop from the frozen policy | durable-runtime | DU-088, DR-051, DR-087, 11 | AC-688 |
| Durable segment admission uses the configured worker budget | durable-runtime | DR-051, DR-088, 11 | AC-689 |
| Continuation policy changes preserve durable failure history | durable-runtime | DU-088, DR-036, DR-089 | AC-690 |
| Hosted work claims carry lane-specific limits through every provider | durable-persistence-and-outbox | DU-088, PR-087 | AC-691 |
| Durable operational sweeps use a host-owned inactivity threshold | management-and-querying | MG-040, MG-084, 15 | AC-692 |

## Independent workflow storage

The [change](../openspec/changes/isolate-workflow-storage-contention/proposal.md) preserves the three supported roles. SQL Server needs a separately verified first-create and offline cutover. The current provider remains experimental.

| Requirement | Capability | Numbered contract | Acceptance |
| --- | --- | --- | --- |
| First-release provider ownership and schemas are exact | durable-persistence-and-outbox | PR-024a, PR-088–090 | AC-693–696 |
| Server workflow writes isolate unrelated instances | durable-persistence-and-outbox | PR-088 | AC-693 |
| Indexed work selection preserves delivery boundaries | durable-persistence-and-outbox | PR-089 | AC-694 |
| SQL Server format replacement preserves obligations offline | durable-persistence-and-outbox | PR-090 | AC-695 |
| Storage qualification distinguishes independence from exclusion | quality-and-verification | PR-088–090 | AC-696 |

## Provider optimization verification

| Capability | Acceptance | Existing authority | Verification owner | Evidence |
|---|---|---|---|---|
| `quality-and-verification` | AC-697 | [PR-088 and PR-089](specs/10-provider-model-and-extensibility.md#pr-088-independent-workflow-storage) and AC-693 through AC-696 as applicable | PostgreSQL workflow optimizations qualify native plans against real decisions | [Tasks](../openspec/changes/optimize-postgresql-workflow-storage/tasks.md) 2.1 through 4.3, real PostgreSQL |
| `quality-and-verification` | AC-698 | [PR-088 and PR-089, plus PR-090](specs/10-provider-model-and-extensibility.md#pr-088-independent-workflow-storage) and AC-693 through AC-696 as applicable | SQL Server workflow optimizations qualify protected operations under contention | [Tasks](../openspec/changes/optimize-sqlserver-workflow-storage/tasks.md) 2.1 through 5.1, real SQL Server |

## Durable terminal observation

The [observation amendment](../openspec/changes/observe-durable-workflow-state/artifacts/contracts.md) adds two requirements. Existing output, settlement and DAG contracts remain in force.

| Requirement | Capability | Numbered owners | Acceptance |
|---|---|---|---|
| Workflow handles expose durable terminal snapshots independently of output | developer-facing-surface | PR-091, both document 17 declarations | AC-699, AC-700 |
| Durable workflow termination is passively observable | management-and-querying | MG-085 | AC-699, AC-700 |

## Durable lease confirmation

The [confirmation amendment](../openspec/changes/serialize-lease-confirmation-outcomes/artifacts/contracts.md) distinguishes provider acceptance and owner-fenced workflow publication.

| Requirement | Capability | Numbered owners | Acceptance |
|---|---|---|---|
| Pending confirmation repair survives owner contention and transfer | durable-persistence-and-outbox | DU-089, PR-092 | AC-707, AC-708 |
| Trusted confirmation reports the committed provider outcome during owner contention | management-and-querying | MG-086 | AC-707, AC-708 |

Document 15 retains its existing reconciliation diagnostics. No new telemetry dimension or management result is introduced.

## Ordinary execution resources

[AC-701 through AC-706](specs/12-acceptance-criteria.md#ordinary-execution-resources) map the six canonical capabilities to [numbered sources, activation and measurement gates](../openspec/changes/add-shared-execution-resource-limits/artifacts/stage-23-contract.md). Existing throttles, transient pools and protected execution retain separate contracts.

## Outbox settlement destinations

[Amendment record](../openspec/changes/validate-outbox-settlement-targets/artifacts/post-gate-amendment.json) and [verification tasks](../openspec/changes/validate-outbox-settlement-targets/tasks.md).

| Owner | OpenSpec delta | Acceptance evidence |
|---|---|---|
| PR-093 | [Outcomes and historical rows](../openspec/changes/validate-outbox-settlement-targets/specs/durable-persistence-and-outbox/spec.md) | Port contract, settlement and cleanup guards, operator inventory |
| AC-712 | [Cross-provider qualification](../openspec/changes/validate-outbox-settlement-targets/specs/quality-and-verification/spec.md) | Record matrix, interruption schedules and fault controls |

## Internal lifecycle transitions

[Amendment record](../openspec/changes/centralize-internal-lifecycle-transitions/artifacts/post-gate-amendment.json) and [contracts](../openspec/changes/centralize-internal-lifecycle-transitions/artifacts/contracts.md) preserve existing authority boundaries.

| Capability | Proposed owner | Existing boundaries | Evidence |
|---|---|---|---|
| state-driven-runtime | CR-082 in 04 | CR-030 through CR-032 and CR-040 through CR-044 | AC-711, [tasks 2.1 through 4.2](../openspec/changes/centralize-internal-lifecycle-transitions/tasks.md) |
| quality-and-verification | AC-711 in 12 | CR-082, DU-089, MG-086, PR-012, PR-084 and PR-092 | [Tasks 1.3 and 5.1 through 5.2](../openspec/changes/centralize-internal-lifecycle-transitions/tasks.md) |

## Failure of a waiting workflow

[Amendment record](../openspec/changes/admit-waiting-workflow-failure/artifacts/post-gate-amendment.json) and [contracts](../openspec/changes/admit-waiting-workflow-failure/artifacts/contracts.md) add one declared transition. Runtime source is pending.

| Capability | Owner | Existing boundaries | Evidence |
|---|---|---|---|
| state-driven-runtime | CR-083 in 04 | CR-014, CR-014a, CR-030, CR-031 and CR-082 | AC-713, [tasks 2.1 through 3.2](../openspec/changes/admit-waiting-workflow-failure/tasks.md) |
