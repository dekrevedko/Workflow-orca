# Resource-governance protocol verification plan

Status: R00–R08 source, test and precursor hosted evidence gates are reviewed at
b504cc73. The final evidence/status checkpoint is qualified only when its own
PR54 hosted matrix and source-bound read-only attestation pass; see R08-closeout.md
and R08-final-evidence.json. The PR54 completion record carries the final commit,
run and artifact identities without a self-referential evidence commit loop.
The owner authorized automatic sequential completion, Astra 6.2 reviews and
periodic master synchronization.
This file is the resumable plan; a planning checkbox is not execution evidence.

Branch: `codex/resource-governance-tla-coverage`.
Checkout: `C:/oc-resource-tla-plan`, an independent clone with origin set to GitHub.
Initial reviewed dependency: `a15d38ca1b603726ac5057e608001331281e4372` (E00–E08
and D00–D07, draft PR51). Initial fetched/integrated master:
`ed1caad9de2a0af3f74abbedd7661f8d9c0f6671`.
Master does not yet contain those dependencies; this branch explicitly inherits
their runtime/API/private-protocol changes. No merge of PR51 is inferred.

The attempted X: checkout ran out of space. Automatic approval review rejected
removal of ignored old TLC state files as blocked by policy; no removal occurred.
The C: clone keeps new builds/evidence away from the full X: volume. Preserve the
primary X: checkout's fifteen unrelated dirty paths and all other checkouts.

## Scope and completion

Audit durable resource governance and its execution seams: atomic multi-pool
reservation, owner/checkpoint fences, queue/resize fairness, grant activation and
adoption, wake ownership, protected bodies, physical-return/quarantine accounting,
confirmation receipts, and current management/recovery state. Cross-mode transient
pool behavior is a dependency/regression seam; DAG implementation remains separate.
PostgreSQL is the production provider target; SQL Server remains experimental.

Use existing canonical requirements and source ownership. Existing tests/models
may close a case through fresh qualification. New models or production changes
need an actual remaining ordering/ownership question and reviewed design. A model
is not a verified refinement of production, and a terminal status is not physical
settlement. Do not change normative semantics to make an implementation pass.

All cases finish only after their actual source, deterministic assertions,
positive/negative controls, native evidence and Astra review are recorded and the
coherent case is committed. Final area completion also requires actual hosted CI
on the final branch HEAD, exact published artifact/check/checkout identities and
compact retained evidence. No skipped, empty, timed-out, superseded or wrong-source
result receives passing credit. No merge/release or outside-session approval is
authorized; commissioned Astra reviewers are same-authoring-session technical peers.

## Synchronization and execution discipline

1. Fetch master at entry, before each case/review/commit and at least every thirty
   minutes. Record actual UTC fetch time, master SHA and current target.
2. Integrate incoming master at a coherent checkpoint, preserve both sides of
   shared guard/provenance changes, and re-review/requalify affected inputs.
3. Keep immutable historical E/D/resource approvals and evidence at their actual
   executed commits. A fetched ref or selected compatibility subset does not
   qualify a new source tree.
4. Use explicit workspace paths. Keep owned build steps serial in one checkout;
   separate mutation/process work when it would change inputs under qualification.
5. Capture actual compiled discovery and exclusions. Exact TRX name sets and all
   sixteen counters, native exits and before/after source byte identity are gates.
6. TLC requires completed zero-queue normal searches, the exact sole named
   invariant/native12 or configured temporal/native13 counterexample, reachable
   witnesses and meaningful mutation/assumption controls. State bounds, fairness,
   external-return assumptions and inconclusive searches remain explicit.
7. Use actual providers and application processes for recovery claims. Match the
   complete ticket set and exact versions/identities; preserve held capacity when
   ownership is ambiguous. Release gates in finally and observe physical settlement.
8. Save native outputs under ignored `.codex-run/resource-coverage/`; retain compact
   traces/results/configuration and raw source patches, not TLC state databases or
   duplicated repository/build trees. Existing evidence is preserved.

## Ordered cases

The ordering below is provisional until R00's actual inventory and Astra reviews
are complete. Refine boundaries from current contracts rather than multiplying
models for similar names. Do not begin implementation of R01 before its design gate.

| Case | Question | State / next artifact |
|---|---|---|
| R00 — inventory and area design | Which requirements, actual production paths, compiled assertions, models and provider/process boundaries are covered? | Complete; inventory and R01 design approved by Astra 6.2; see R00 review/evidence. |
| R01 — atomic reservation and admission | Can multi-pool capacity or FIFO promotion commit after the observed owner/checkpoint has changed, or reserve only a partial ticket set? | Local qualification complete at2b9c6a31:24 runtime rows,17 profiles,8 source controls/16 positives,186 ordinary regressions; Astra approved. |
| R02 — queues and resize | Do upsize/downsize/release/cancel races preserve the specified partition-wide eligible FIFO prefix, conditional disjoint progress and issued/quarantined capacity? | Local qualification complete at51e9f491:24 provider rows,21 profiles,9 source mutants/18 positives,194 ordinary cases; Astra approved. |
| R03 — grant ownership and adoption | Which committed grant survives workflow publication/CAS loss, crash or replacement, and when can it be adopted or released? | Local qualification complete at f0a24648:143 runtime rows,33 profiles,8 OS cuts,1 old-binary case,15 source mutants/30 positives; metadata f6eea6eb passed324 guards/40 specs and12 packages. Astra approved; final actual-head/hosted gates remain open. |
| R04 — grant wake and continuation | Can duplicate/stale wakes, ingress/timeout or host replacement drive an unowned continuation or lose newly runnable work? | Local qualification complete at25d11f4f:10 profiles,28 rows (4 unsafe-caller controls),5 source faults/10 positives,324 guards/40 specs/12 packages and243 ordinary rows; Astra reviewed; final actual-head/hosted gates open. |
| R05 — protected body and physical settlement | Can recovery/retry/termination enter a protected body without the exact scoped obligation, or release capacity before definite return/fence? | Local qualification complete atc803525a with master9131:37 profiles,95 rows (4 unsafe caller controls),14 faults/28 positives,143 R03 +33 policy/capacity +270 ordinary +1 masterPG rows,12 packages,324 guards,40 specs. All three Astra peers approved exact4.28MB packet; final R08 actual-head/hosted gates remain open. |
| R06 — confirmation and quarantine | Do concurrent/replayed Released/AlreadyConfirmed receipts identify the complete original ticket set and preserve quarantine on mismatch? | Local qualification complete ate5a2d3c1:15profiles,33runtime rows,13faults/26flanks,9harness negatives,R05reg95/R03reg143/policy33/ordinary270/masterPG1,12packages/324guards/40specs. All three Astra peers approved exact1.37MB623-payload packet; see R06-astra-evidence-review.md. Final R08 actual-head/hosted gates remain open. |
| R07 — management and current-state recovery | Do latest-state reads, version/CAS/backoff, configuration changes and public management/installed-package paths preserve authoritative accounting? | Local qualification complete: c458bca4 passes96runtime+3wire/36reusedprofiles/43faults+86flanks/all608requiredregressions/12packages/324guards/40specs. Exact five-owner docs/guard/pin successor0da3098c freshly passes324/40/12packages; allthreeAstra peers approve split-source closeout. See R07-astra-replay-owner-evidence-review.md. Installed/whole-area/final-head hosted remains R08. |
| R08 — final area qualification | Does the final actual branch head satisfy all scoped model/runtime/control/provider/process/package/CI gates? | Implementation b504cc73 passes all13 hosted workflows/76jobs/75artifacts, all23resource lanes (452native+3wire,169model executions/133distinct,107faults/214flanks), installedSQL/36harness/12packages/324guards/40strict/304ordinary and bothdamagedtrees. Astra reviews and compact raw evidence are in R08-final-evidence.json and R08-astra-evidence-review.md. The evidence/status successor requires its own actualHEAD CI and read-only attestation recorded on PR54; earlier green results do not satisfy that final gate. |

## Existing foundations to verify

- `verification/tla/durable-resource-grant`
- `verification/tla/resource-pool-resize`
- `verification/tla/durable-resource-grant-wake`
- `verification/tla/late-protected-step-lease-release`
- `verification/tla/lease-confirmation-race`
- Ephemeral resource-grant/retry-capacity and prior D04/D06 ownership/settlement seams
- Current governance/provider certification and public behavior scenario hosts

Evidence and reviews belong under `verification/tla/resource-coverage/`, prefixed
R00–R08. Each record must distinguish design approval, implementation, actual
executed source, checkpoint, hosted qualification and remaining scope. The final
evidence/status successor must receive its own real HEAD CI; attest that final
result externally/read-only rather than creating a self-referential commit loop.

## Resource checkpoint history

- R00 integrated master `bc6f142b4381cf132b8584749f39727a52dd6805` in merge
  `9767308a07801bf11b4dd9e87119771b2523e8b4` (tree `a5f80bc11155b41382c0164556ca9b992e8a4491`). Both parent guard
  projections retained. Canonical-byte qualification: Release0 warnings/errors,
  Infrastructure324/324, strict OpenSpec40/40, twelve local packages. Initial
  discovery remains attributed to a15d38ca; two CRLF validation failures retained.
- R00/R01 Astra inventory, formal and provider design reviews approved. These are
  same-session technical reviews. Runtime and TLC execution for R01 is pending.

- R01 implementation checkpoint: Astra approved the runtime inventory, finite
  module, source-capture successor, exact configuration/registry pins and hosted
  routing. Final clean-commit execution remains pending. R03 barrier metadata
  discrepancy is tracked separately in R03-barrier-candidate.md.

- R01 local evidence: `2b9c6a31` passed24 provider rows,17 finite profiles,8 actual
  source mutations with16 passing flanks,186 ordinary provider cases and49
  validator checks. Both registry/config weakening controls reject clean candidate
  commits. Astra approved implementation and evidence. Compact archive retains
  native outputs and exact identities; final R08 hosted/actual-head proof is open.

- R02 design/implementation: Astra approved mixed-pool debt, historical binding,
  optional closed-head retention and release-vs-shrink CAS evidence; separate
  bounded DebtSpec preserves the old10 searches and adds11 profiles. Actual
  clean-commit21/24/9 qualification and final R08 hosted evidence remain open.

- R02 local evidence at `51e9f491`:24 provider cases,21 profiles including the
  unchanged10 legacy searches,9 source mutations/18 positives,194 ordinary cases
  and49 validator checks passed. Astra approved exact native proof and source
  restoration. Compact paired parent/final evidence retained. R03 and final
  R08 hosted/actual-head gates remain open.

- R03 reviewed source successor: all three Astra6.2 peers approved the runtime,
  private-format/upgrade boundary, finite causal experiment and strict harness.
  The source checkpoint includes a behavior repair (real checkpoint-fenced active
  confirmation and truthful causal facts),39 logical rows per backend,8 OS cuts,
  actual old-binary compatibility and15 source controls. Current R01/R02 shared
  fixture pins were reviewed as successors; historical evidence is unchanged.
  Exact committed qualification, evidence review and final R08 hosted proof remain
  open. See R03-astra-implementation-review.md for the byte identities and limits.

- R03 local evidence: clean f0 source passed33 profiles,143 selected runtime rows,
  eight literal OS cuts, actual old-binary compatibility,15 source controls/30
  positive flanks,48 predecessor provider rows,38 predecessor model profiles and
  17 predecessor controls/34 flanks. The ordinary239-case run overlaps selected
  tests. Astra independently reviewed native identities, counters and raw proofs.
  Clean metadata checkpoint f6eea6eb passed324 Infrastructure guards,40 strict
  specs and12 freshly packed current assemblies. Compact evidence archive (633 payloads plus their manifest)
  is about1.54 MB. Runtime/model proof remains at f0; final R08 freshly qualifies
  the final actual branch HEAD and hosted artifacts.

- R04 local evidence at25d11f4f: all10 unchanged GrantWake profiles,28 exact
  runtime rows (12 new,12 Hosted conformance flanks,4 unsafe caller controls),5
  source faults/10 positive flanks and2 actual negative candidate gates passed.
  Astra independently checked1,707 captured paths/1,703 distinct Git blobs and
  complete native inbox/W/G/body/continuation proofs. Same source passed324 guards,
  40 strict specs,12 fresh packages and243 ordinary cases (overlapping coverage).
  Compact archive retains113 payloads plus manifest, about520 KB. R05 and final
  R08 actual-head/hosted gates remain open.

- R05 repair design668cc68b and tests-only baselinee678127a are committed. The
  exact13-row baseline has6 passes/7 ExpectedRed; it is not product qualification.
  Astra approved LeaseDispatch41b9f67c bounded development gate:30 profiles,
  normal8,050,915 distinct/zero queue,12 named mutation and17 reachability traces.
  Runtime repair and fresh current-source/provider/guard/hosted gates remain open.

- R05 local evidence atc803525a integrates master9131 and freshly passes37 model
  profiles/95 native rows/14 faults with28 positive flanks plus the scoped current
  regressions, packages,324 guards and40 specs. Three Astra6.2 peers independently
  approved the exact archive (1,432 payloads,4,282,989bytes). Historical7d raw role
  metadata and d00 ordinary269/270 remain attributable to those actual trees; the
  child acknowledgement-loss oracle was reviewed and corrected, then all270
  ordinary identities passed on c803. No full-tree proof is inherited by a later
  evidence commit. R06/R07 and final actual-head hosted R08 remain pending.

- R06 local closeout2099f7e0 records actuale5a2d3c1 qualification and all three
  Astra evidence approvals. The exact archive is1,374,326bytes/623payloads plus
  manifest;15profiles/33runtime/13faults/26flanks/9harness negatives passed, with
  scoped regressions, packages,324guards and40specs. Final R08 is still open.
- R07 initial tests-only baseline has12 actual rows,3passes/9named ExpectedRed.
  Native W/G boundaries and all archived payloads were independently checked by
  all three Astra peers. Original unchanged R02 passes24/24; existing54 is46pass
  plus8 inherited Hosting precondition failures. See R07-astra-baseline-review.md.
  No R07 production repair, compatibility choice or complete-row credit follows
  from this checkpoint; automatically continue the bounded reviewed repairs.
- R07 first repair is approved at candidate8d9cfb86:12management/24R02 and3
  named source kills/6 passing four-row flanks. Unknown/numeric parsed phases
  accidentally reaching new branches were rejected in development, then corrected
  with exact persisted-phase/instance guards and fully fresh evidence. Compact
  approved archive182,647bytes/57payloads. See R07-astra-first-repair-review.md.
  Continue the eight inherited fixtures, then the next reviewed9-row baseline;
  no whole-R07 or later-HEAD proof is implied.
- R07 inherited fixture successor at candidatea673fc65 freshly passes54 original
  native identities. Provider/inventory peers approved the canonical W/scoped G
  setup, full receipt integrity and nonmutation assertions. An empty/partial FIFO
  replay oracle was strengthened before the final repeated execution. Compact
  packet44,197bytes/16payloads. See R07-astra-fixture-successor-review.md. Proceed
  automatically to the reviewed9-row detached baseline; no new production gate
  is established by the fixture correction.
- R07 detached baseline at tests-only8564e2d0 adds9 native rows (3ActiveEmpty
  pass/6Q membership ExpectedRed). The current21 class is15pass/6red; all three
  peers approved baseline and bounded repair direction with explicit original-
  evidence/receipt-metadata/unavailable-history/transfer/tombstone conditions.
  See R07-astra-detached-baseline-review.md. No later assertions or new product
  qualification are inferred; continue the approved bounded repair automatically.
- R07 detached candidate6b29558a is approved by all three peers:24management,
  7actual source kills/14 passing flanks, and33 direct R06 regressions including6
  native SQL controllers/4 recorded kills/2 live winners. Exact packet808,217bytes/
  240payloads plus manifest. Review found and reproduced an additional unmarked
  X1/Y1/Y1 false-completeness shape on all three providers before the cache-only
  correction; that authentic3-red supplement is45,893bytes. The added
  QuarantineSplitCache schedule increases the provisional R07 target from12 to13
  logical provider schedules (39 rows), hence96 total with existing54, memory
  retry1 and hosted2. Remaining cases and final clean/hosted gates are still open.
  See R07-astra-detached-implementation-review.md; do not inherit its proof as a
  whole-tree qualification of the later metadata checkpoint.
- R07 IntegrityViews tests-only8a68c282 executes3 actual named FuturePhase reds:
  damaged later rival is shown Queued/empty, enumeration yields an earlier valid
  owner, and no phase error appears. Source/native packet29,225bytes/15payloads
  matched by all three Astra peers. Narrow selected canonical-phase guard approved;
  later five phase/eleven foreign-ticket/actual loss assertions remain unexecuted.
  See R07-astra-integrity-baseline-review.md. Continue automatically after this
  tests-only checkpoint; full R07/local/hosted qualification is still open.
- R07 integrity candidate81355413 is approved by all three peers:27management,
  18 phase probes/restores,33 consumed ticket variants,3 actual loss schedules,
  7 source kills/14 passing flanks and33 direct R06 regressions. Exact archive
  477,870bytes/239payloads. No new model/API/wire or authority; source/tree limits
  and remaining gates are in R07-astra-integrity-implementation-review.md. Continue
  automatically to quarantine age and remaining current-state cases.
- R07 QuarantineAge tests-only047ef8ff executes3 named native timestamp reds.
  Each first Held-to-Q transition is W8 at00:00:30; parent W13 at00:05:30 causes
  existing/cold diagnostics to report the later time while G6/body1/merge1 stay
  unchanged. All three Astra peers approve the fixture/raw baseline. Compact
  archive50,495bytes/14payloads; see R07-astra-quarantine-age-baseline-review.md.
  A concrete additive Runtime.Protocol/wire/writer gate is separate; no production
  repair or full R07 completion follows from these three expected failures.
- R07 quarantine-age candidate241b0aeb is approved by all three Astra peers:
  current30management, original/successor95R05+33R06,8named source kills/16flanks,
  three actual old-writer output/native-parent chains and three current-reader
  compatibility/precision roundtrips. Release0/0,12fresh packages/API1 and the sole
  nullable Runtime.Protocol property are verified. Exact archive2,325,538bytes/
  729payloads; all4,223candidate paths/4,025distinct blobs rehashed. Initial API
  capture/final feed Hosting binaries differ but match the same surface; final
  package checks bind final binaries independently. See the bounded review note;
  no full R07 or later-HEAD/hosted qualification is inherited. Continue to the
  remaining current-state cases automatically.
- R07 LatestHead/ReadCut tests-only candidated0c72bdf is approved by all three
  Astra peers: current36native rows,6source kills/12flanks, per-provider10valid/
  36cold+warm invalid current-head calls, two complete raw native states/four
  read-cut endpoints and separately bound B proof. Initial bd9 development
  false-pass paths were corrected before fresh execution. Exact950,063byte/
  102payload packet and all4,230paths/4,032Gitblobs checked. No production or new
  model change. See R07-astra-latest-readcut-implementation-review.md. Legacy,
  InMemory retry, hosted pacing, combined R07 and final R08 remain open.
- R07 retry/hosted tests-only candidate889d2762 is approved by all three Astra
  peers: native5 (only3new),3x32genuine CAS losses, exact successful/replay/conflict
  and full state, real hosted5s/20s T25 recovery and joined T0 cancellation,
  4source kills/8flanks. Exact489,173byte/70payload packet and all4,237paths/
  4,039Gitblobs checked. Initial compile-error control and c82 trial are not
  qualified. Current provisional accounting93 before LegacyResizeReplay3; no new
  product/model change. See R07-astra-retry-hosted-implementation-review.md.
  Continue automatically to legacy replay and combined R07, then final R08 gates.
- R07 LegacyResizeReplay tests-only candidate046fefab executes3 native named reds
  using actual historicalc869b408 Hosting. Each captures wrong immediate deadline
  and A capacity1 with later B snapshot capacity3, with no replay mutation/history.
  All three Astra peers verified26payloads/fullcurrent+historicalGitclosures and
  approved the baseline; unchanged original Hosting1passes separately atd3139cde.
  See R07-astra-legacy-resize-baseline-review.md. No passing or product-repair
  credit. Owner choice for unavailable original responses remains pending; the
  proposed narrow latest proof preserves provable old replay. Other independent
  qualification preparation may proceed while that compatibility gate is open.
- R07 combined gate design0187e566 is approved by all three peers. Reusable
  protocol probe preparation candidate614e4658 passes3existing Age rows plus
  3separate precise wire regressions and14harness negatives. All189payloads and
  fullcurrent/twohistoricalGitindices were independently checked; receipt-write
  cleanup, exact stage paths/nativeW8→9, and trusted PE identities are repaired.
  See R07-astra-probes-preparation-review.md. Direct helper sourceClean=false is
  explicit; complete96/current pins/CI/combined and R08 remain
  open. No production or accepted legacy policy is implied.
- R07 helper clean main subsequently passes at41c0dd86, sourceClean=true,
  SDK10.0.403/fullcurrent4256paths4058blobs/twohistoricalindices. All three peers
  verified its exact receipt. Actual full-class discovery confirms96 distinct
  active rows plus3observational exclusions, with each retry counted once; it
  supplies no passing runtime credit. Concrete legacy proposal b1331825 is
  technically approved by all three peers, including old nonnull-minimum tests
  and exact contract/diagnostic/release-note text. See
  R07-astra-legacy-repair-option-review.md. The owner's compatibility choice is
  still pending; do not treat silence or these technical reviews as acceptance.
- R07 implementation gate selects technical optionb1331825 under the user's
  explicit automatic-area branch authorization. The session's owner-before-code
  restriction was unnecessarily narrow and is superseded for reversible branch
  implementation by R07-legacy-resize-implementation-gate.md. No owner/outside or
  deployment acceptance is inferred. Continue the selected repair, exact tests,
  eight faults/sixteen flanks, Astra implementation/evidence and combined/R08 gates.
- R07 legacy candidate8bbbadd5 is approved by all three peers: exact same-payload
  proof/historical arithmetic/unavailable response, modern replay and mixed-writer
  usability. Fresh96 runtime rows, each provider9inner variants/8old writes/2marks/
  92nonmutating calls, actualW8→9old serializer chains;8faults/16flanks; Release0/0,
  12byte-exactpackages/API1. Exact164-payload2.36MB packet/source closures and
  attribution are in R07-astra-legacy-implementation-review.md. The review-caught
  duplicate full-payload copy was fixed and all runtime/controls refreshed.
  Continue automatically to the approved combined gate; no full R07 or later-HEAD
  qualification, owner/deployment approval or hosted R08 completion is implied.

- R07 combined implementation candidate consolidates96 exact runtime identities,
  36 reused profiles and43 source faults with two native passing flanks each.
  Development execution passes96/43/86 with actual old binaries; strengthened
  parsers recheck raw ownership, age, legacy identity and provider-cell evidence.
  Tracked read-only harness probes reject23 runtime/parser/function-level cases
  plus five control-stack/outcome/fresh-output cases. These are development and validator facts,
  not fresh clean-entry or final-head qualification. Current runtime inventories
  and acyclic cross-pins are reconciled; source inventory516/1918, active360/1230,
  immutable866-row retired ledger unchanged. Exact R07 canonical/prerelease
  projections preserve historical approval bytes. See the combined implementation
  candidate/review; clean entrypoints, actual clean damaged candidates, combined
  evidence review and R08 installed/whole-area/hosted remain open.

- R07 complete code-source c458bca4/tree d522873e is approved by allthreeAstra
  peers:96native+3wire,36profiles,43sourcekills/86flanks(49failed/98passingrows),
  23/4/5validator probes and2actual damaged trees;all608required predecessor/
  process/old/ordinary executions,Release0/0,12actualpackages/324Infra/40strict.
  See R07-combined-evidence.json/.zip andR07-astra-combined-evidence-review.md.
  The prior v2 omission is closed; qualification stays atc458,not this evidence
  checkpoint. Fiveowner mirrors still require the separately reviewed docs/guard/
  derived-pin alignment and324/40;no R07localcompletionorR08credityet.

- R07 five-owner replay alignment implementation is approved by all three Astra
  peers at manifest481716c9: five exact documents/seven replacements, mandatory
  live successor/reverse/rollback/drift guards, six guard integrations and nine
  digest-only pin files. Historical approvals and runtime/model bodies stay exact.
  See R07-astra-replay-owner-implementation-review.md and the prospective split-
  source amendment. Committed-successor324/40 and local closeout remain pending;
  c458 code evidence is not relabeled. Continue automatically through R08.

- R07 local closeout is approved by all three Astra peers. Code/TLC/control/all608
  regression evidence remains atc458; exact five-owner docs/guard/pin successor0da
  independently passes Release0/0,12source-boundpackages,324Infrastructure and
  40strict. Its 1,001,800-byte91-payload packet rehashes every source/member and
  preserves 4,285 path entries/4,087 distinct Git blobs. Final v4 completes with
  MSBuild reuse disabled; earlier interrupted/assisted trials earn no final credit.
  See R07-replay-owner-evidence.json/.zip and the exact evidence review. R07 local
  scope is complete; continue to reviewed R08 installed/whole-area/final-HEAD CI.

- R08 design1fc688fd is approved by allthreeAstra peers; R07 checkpointf85514f8
  satisfies entry sequencing. See R08-installed-operator-design.md and exact design
  review. Implement new public-package consumer/runner and exact-head workflow;
  qualify both actual SQL providers, validator/precondition controls, all maintained
  area lanes and ordinary304. Then review compact artifacts and rerun hosted checks
  on the actual final evidence/status HEAD. Counts are scoped and recomputed from
  the frozen workflow. PR51 remains OPEN/unmerged; no publication/merge authority.

- R08 exact implementationabfb75de is approved by allthreeAstra peers against5324.
  New public external consumer and controller, full semantic/identity harness and
  exact-head installed/readiness workflow are reviewable. Dirty developmentv5 uses
  actual0dapackages:6journeyPIDs+1BCLmetadata process,12/8packages,13PEmeasurements,
  36harnesscontrols; separate actual wrong-checkout+4optimized negatives pass.
  See R08-implementation-manifest.json and R08-astra-implementation-review.md.
  Commit this coherent source phase, run fresh clean readiness/both damaged trees,
  then all23area lanes/inherited hosted campaigns and exact finalHEAD attestation.

- R08 clean implementatione931 passes local readiness:12freshpackages,bothSQL
  installed/36harness,324Infrastructure/40strict,304ordinary andtwoactualdamaged
  candidates. First hosted run stillfails: Linux321/324guards reveal three platform
  assumptions; inheritedD02/3/5sourcepins andD06ordinary gate require current-input
  reconciliation. FreshE931Hostingdiscovery proves145=135+10, exactlytwo newnormal
  pacingrows/no removed143priornames andtwo missingCompilecontributors. Allthree
  Astra peers approve exactboundedrepairdesign35aa1677; see hosted-gates design
  and review. Preservehistoricalevidence, fixcurrentgates, freshlyqualify successor
  and all13workflows/76jobs/75artifacts, thenrepeatactualfinalHEAD. No R08 completion.

- R08 hostedrepair12-file implementation2c1627d7 is approved by allthreeAstra peers
  ondesigncheckpoint1d9aefe2. Three guard portability lines,18currentDdigestfields,
  honest145/135/10 Hostinginventory with53sourceinputs, andcurrentdrivercommitment/
  count literals preserveallpriorrows/exclusions/oracles/historicalbytes. Current477R
  pins requirezero derivededits. FocusedWindows3/3 is development only. Commit and
  runfreshaffectedD/controls,both135+10routes,324/40 andall13hostedworkflows; actual
  finalHEAD attestation stillmandatory. See exact implementationmanifest/review.

- R08 successor82f passes complete localheadreadiness again (324/40/304ordinary,
  installedSQL/36harness/twoactualdamagedtrees). NewhostedR02Controls correctly
  rejects the seventh mutant's CS0103/noTRX after sixkills; old injected state is
  outside R07's extracted replayhelper. AllthreeAstra peers approve exactsingle-
  expression successor83eb27aa/designfa081957, preserving all9cases/oracles and
  requiringfresh9kills/18flanks. No product change; allother22resource jobs passed
  the earlierE931campaign. Currentactual-final-HEAD hosted qualification staysopen.

- R08 implementation b504cc73/tree61289841 passes all13applicable hosted workflows,
  76successful jobs and75downloaded service-digest-matched artifacts. Allthree
  Astra peers approve the source-bound native evidence:452selected passing rows,
  3wire workers,169TLCexecutions/133distinct profiles,107case-qualified source
  faults/214passingflanks; all472nonfixtureTRXs inspected. Installed public
  packages pass sixproviderjourneys+separatePEhelper,36harness rejections,
  12packages/8restoredproducts,324Infrastructure/40strict/304ordinary,2actual
  damagedtrees andcheckout/optimizedentrypoint negatives. Offline reviewer
  resolver negatives are separately counted. All75artifacts have actual producing
  job/attempt/check/uploadID/digest provenance;57head/18observedmerge/1metadata.
  Inherited ordinary Hosting retains143priornames andadds2pacingrows,145=135+10;
  separately audited inherited controls/restart/consumer/package outputs retain
  their actual source. Fresh affectedDqualification remains attributed to82f.
  See compact R08-final-evidence.zip/.json andexactreview. Commit the coherent
  closeout and repeatall13/76/75 atits actualHEAD. Record that finalresult in
  PR54 andignored R08-final-head-attestation.json without amendingthecheckpoint.
  No merge/release/outsideapproval ornextarea is implied.
