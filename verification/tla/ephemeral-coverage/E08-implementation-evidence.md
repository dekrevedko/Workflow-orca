# E08 — CI and ephemeral area closeout

Date: 2026-11-27. Status: complete; [independently approved by Astra 6.2](E08-astra-review.md).

The frozen implementation is `5292f94bdec6bdec1fdf92b9f64f74a44c0c7001`, tree
`6f65bf9cb0a222ce561108d5b2c1bb85a97bba4b`. It includes master
`2e1afcc2f70e71e6554074a785984c8ccb64b121`, unchanged at entry, periodic checks,
candidate review and the final-evidence fetch. The [design](E08-ci-closeout-test-design.md)
and [Astra design approval](E08-astra-design-review.md) precede implementation;
the [candidate review](E08-astra-candidate-review.md) approves the exact bytes
frozen for qualification. E08 changes CI, rejecting qualification entry points,
source-capture bookkeeping and documentation. It changes no production runtime,
TLA+ transition, configuration or search bound.

## Executed qualification

| Check on the frozen tree | Actual result |
|---|---|
| Complete ephemeral project | 691 required display names passed; zero additional, skipped or failed rows |
| Complete core project | 408 required display names passed; zero additional, skipped or failed rows |
| Selected inventory/corpus/API/shutdown guards | 47 required display names passed; zero additional, skipped or failed rows |
| Nine registered model suites | All 216 exact profiles meet their reviewed expected criteria |
| Qualification acceptance checks | All 42 independently constructed checks pass, including real native exit7 rejection |
| Workflow routing audit | 1,036 actual owning input paths covered on both PR and master push; all five copied-workflow negative controls rejected |
| Current wait focused/control profiles | All 28 meet their exact expected criteria |
| Real runner classifications | All six actual cases match their intended classifications: Passing, Expected, Unrelated, ParseError, Timeout and UnrelatedTemporal |
| Historical wait compatibility | All 44 comparisons pass: 41 semantic/dedicated inputs, two tool/bootstrap inputs and the authenticated common-checker comparison |
| Workflow syntax | All three affected/retained workflow YAML files parse with PyYAML BaseLoader |
| Prior case archive integrity | All seven E01–E07 archives reopened; all 1,621 entry lengths and SHA-256 hashes match, and each tested commit/tree is an ancestor |

The 216 profiles comprise 41 normal searches, two positive controls, 99 reachable
witnesses and 74 targeted model mutations. The 43 normal/positive searches finish
with nonempty state counts and zero queued states. Each witness/mutation must
produce its one exact expected named violation; an unrelated violation, parser
failure, timeout, omitted profile or incomplete search cannot qualify. Expected
counterexamples are deliberately negative evidence, not production failures.

| Registered suite | Profiles |
|---|---:|
| E01 attempt election | 17 |
| E02 retry and physical capacity | 35 |
| E03 shutdown quiescence | 29 |
| E04 exact resource grants | 27 |
| E05 structured joins and admission | 24 |
| E06 continuation commit boundaries | 42 |
| E07 retention eligibility | 24 |
| Existing start idempotency | 8 |
| Existing start-key retirement | 10 |

All model/source records identify the frozen commit and an empty tracked diff.
The wrappers require clean source before and after execution, new nonexistent
output directories, native exit0, exact registry/profile/config identities and
matching copied config hashes. Runtime qualification restores/builds the solution
and validates native results against the reviewed E07 required-name authority.
It checks a successful run summary and all sixteen TRX counters, as well as every
required row. Additional passing rows are permitted; missing or skipped old rows
cannot be replaced by unrelated passes.

Qualification ran locally on Windows x64 with .NET SDK10.0.403 and the existing
checksum-pinned Temurin21.0.9+10/TLCv1.7.4 toolchain. No externally supplied package
feed was used. E06's exact package-feed/API comparison remains attached to its
own evidence; this run does not establish new provider or native execution.

## Maintained CI and rejected false-green paths

The [registry](qualification-suites.json) pins the exact nine-case set and unique
module/directory targets, reviewed LF-normalized profile digests/counts, literal
name-to-config bindings and current 300-second/1GiB budgets. It avoids copying a
second set of 216 profile definitions. The [reproduction guide](qualification.md)
uses the same maintained entry points as CI.

The new ephemeral workflow runs E01–E07 in seven independent Windows jobs with
fail-fast disabled and 45-minute budgets. Its separate 30-minute runtime job
executes validator/routing checks and the full required runtime/guard identities.
Always-run artifact steps retain JSON, logs, model/config inputs and TRXs even
after failure. The aggregate job requires success from both model and runtime
dependencies; skipped, cancelled or incomplete jobs cannot satisfy it. Existing
start CI uses the same qualification wrapper for its two suites. Existing wait
CI retains its separately budgeted full-bound jobs and controls.

The path audit covers scoped engine/core/abstraction/test inputs, common scripts,
tool/build pins, registered models, owning canonical/change requirements,
numbered contracts and evidence/plan inputs. Component-local `*` and final `/**`
have distinct supported meanings; unsupported glob forms reject. Five controlled
workflow copies fail when the PR solution or push registry trigger disappears,
when either Core subtree narrows from `/**` to `/*`, or when the seven-case
command is hardcoded to E01. The frozen audit includes the committed candidate
review, accounting for its one extra path over the draft's 1,035.

Candidate review also required separate module/directory targets, exact dynamic
matrix dispatch, all outcome counters and authentication of the checker's
source-capture region. Those findings are resolved before the frozen execution.
No hosted job has run for this branch: CI configuration and successful local
execution of its entry points are distinct facts. No push or PR was requested.

## Retained proof and historical boundaries

The [machine evidence](E08-evidence.json) retains every profile command/result,
current source-manifest count, runtime display name, validation/routing record,
historical comparison and prior-case integrity result. The [portable archive](evidence/2026-11-27-E08.zip)
contains 1,223 entries /2,745,808 bytes, SHA-256
`2dde3aed27910f6d320423d9eb22a3b3ac7a94edd4cf9b1a1bf523d053bd56da`.
Every entry was reopened and checked against its length/hash. It includes raw
inputs, logs, TRXs, exact executed controller and a portable launcher whose only
change is its default repository path. Reproduction notes distinguish original
absolute provenance paths from user-selected checkout/output paths. Frozen source
copies retain candidate document states; subsequent closeout projections do not
rewrite tested source or historical evidence.

The twelve complementary historical wait searches completed at
`66f0bc15d5f29c977a669a755ecf2ef2ac7804ac`. Their 41 semantic/dedicated inputs and
two tool/bootstrap inputs remain identical. The current common runner's capture
region is authenticated at SHA-256
`4b0fa82ecbd6f121fe6d865b7e15fcef1b81d62bcec8798c6e92f6c4457987b8`
before separating it from the historical checker execution body. That remaining
body matches at SHA-256
`b8ff6b7275f5edaeac7f7d7c70da621029230c92c138e73f47e5fdb978bb7742`.
E08's actual common-runner edit only adds the new workflow to captured provenance.
This is a local closeout comparison, not a recurring CI gate that forbids later
legitimate wait requalification. The twelve old searches are not relabeled as a
new full-bound run; the original six joint searches remain inconclusive. The 28
focused profiles and six runner classifications above are fresh executions.

## Area decision and handoff

The [area record](area-coverage-2026-11-27.md) connects every E00–E08 question to
its actual evidence and review. E00's inventory and independent verdict remain
the entry authority; E01–E07's implementation/evidence verdicts and archives
retain their exact tested cuts. E06's eight amendment stages are complete and
its reviewed runtime/causation repairs pass the inherited suite. E08 adds no C#
declarations: the final inventory remains 439 physical files /1,829 declarations,
283 active files /1,141 declarations and 866 retired dispositions. There is no
silent excluded-test resurrection or new production safety gap closed by wording.

Coverage is limited to the stated finite model domains and concrete controlled
runtime schedules. It does not establish an automatically checked unbounded C#
refinement, effect-safe retries, post-retirement deduplication, a bound on all
memory, arbitrary nonreturning-user-work progress, native execution or durable/
provider correctness. Each model retains its own external-return/fairness and
source-boundary assumptions. Hosted CI remains unrun.

The [durable-area plan](../../../docs/implementation/tla-durable-verification-plan-2026-11-27.md)
is a later handoff, beginning with D00 inventory/master synchronization. It keeps
the pending-resume cause/timestamp lineage question explicit and requires
provider/persistence/old-record evidence before a repair. No durable implementation
belongs to this ephemeral closeout. The [main ledger](../../../docs/implementation/tla-verification-coverage-plan-2026-11-27.md)
records E00–E08 complete under the [final independent area verdict](E08-astra-review.md).
