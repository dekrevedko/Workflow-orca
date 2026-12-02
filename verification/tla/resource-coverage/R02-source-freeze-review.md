# R02 implementation source checkpoint

Verdict: Astra6.2 inventory, provider and formal technical peers approve this
implementation for a coherent committed checkpoint. Reviews are same-session;
this is no outside, owner or merge approval. Clean frozen execution is pending.

Runtime inventory pins13 actual source files and24 native identities: four reused
relational cases per provider, four new cases per relational provider, and eight
shared-backing InMemory rows. New rows distinguish review-marked original mixed
tickets across shrink/debt/restore, original recorded result versus changed live
snapshot, separate pool/capacity binding, closed head versus blocked live head,
and a release winning a prepared shrink before retry. The stale attempt inspects
the independently winning head and actual conflict version before automatic retry.

Development24/24 passed. A PostgreSQL fixture originally reused a redacted
DataSource.ConnectionString, so its four new rows failed authentication before
assertions. A narrow internal raw-container accessor repairs the fixture without
logging credentials; those earlier failures receive no product/coverage credit.
The restored-capacity assertion added after provider review has its own named
R02.DebtBlocksAdmission oracle. No product/API source changed.

The isolated DebtSpec uses the old variable tuple. The original6,353 module bytes
and old10 config blobs/profile declarations are unchanged. A development20-run
matched all original classifications/config hashes/state counts; full named-state
values/action headers match after sorting only variable display order. Final21
run will repeat this comparison, without treating printed ordering as semantics.
New11 profiles: one bounded safety, seven mutations and three witnesses. A restore
actually reevaluates the FIFO queue before snapshot; the extra false-free control
ignores retained X units and reaches an incorrect T grant at that restore cut.
The old temporal control is a no-drain stutter with unchanged fairness; its sole
PROPERTIES EventuallyDrained requires native13, lasso and zero queue.

Model identity and complete21-config closure are pinned. The runtime registry is
pinned before parsing and all13 source hashes must match. Native exact named rows,
all16 TRX counters, source cleanliness, completed model queues, actual copied
configuration/module hashes and distinct provider projects are qualification gates.

Nine source controls have unique row/message/stack oracles, actual binary deltas,
native reverse checks and exact restoration with18 adjacent positives. Static
replacement checks passed; actual kills/flanks await the committed source.
The false-free fault is generalized to an earlier smaller recorded capacity of
the actual pool, as separately approved by both reviewers.

Capture successor approved separately: d796f69fe37a5da8dd2d0e5a00c740cb5aa3c5d13566575d3d1ab13be1670bad
to08b1a8535a0e319e148b87c4b0eb52d61abba81b2c9a25a0f17adacd65227679.
Only the resource predicate expands to six modules so the new workflow/area plan
is actually declared for ResourcePoolResize and later resource suites. Current
auth and HiddenBudget passed among49 validator checks. Historical R01/D07 bytes
remain unchanged. The workflow byte-preserves R01 jobs and adds exact-head R02
model/runtime/control jobs plus checkout artifacts.

Exact reviewed source identities:

- `tests/OrcaCore.ProviderCertification/DurableResourceGrantRaceCertification.QueueResize.cs`: `1e4151da3c82ec2c2709523017f039d40a004a487b590ca88a461c968b3a431c`
- `verification/tla/resource-coverage/R02-runtime-inventory.json`: `98105812774619142a4fa4cdcee008d9a322a8e964045869c8cea3e88033bfb5`
- `verification/tla/resource-pool-resize/ResourcePoolResize.tla`: `58ab1d01901756464b04e334442b5eb53c280603ef0849d8e14e54d7996ffe3e`
- `verification/tla/resource-pool-resize/profiles.json`: `3f0f36c8c2a7fc814c6a27050cd9f1c5aa6a612844de3165d27d41d3acf20b44`
- `scripts/verification/Invoke-ResourceResizeQualification.ps1`: `d16f8030188f4fca9458f08b016599457caa30563774c5e02bf5e4fd3f93f5dd`
- `scripts/verification/test_resource_resize_controls.py`: `374a87f2f741b788c970d0c48ccea6472e96195abb8fa10130ae6bcd1b042d3d`
- `.github/workflows/resource-governance.yml`: `fba0469d7e071cf8653370baf36c3b8820002e93b1188742ef73b6577ce4f8b2`

Config closure: dfde67ca5bc3fb1f725d15e1c1bed6dabb3e93af50e8198f7f4fe33bfe7ac115.

These checks concern bounded governance transitions and multiple actors in one
process. Direct release at a stopped preactivation cut is not proof of workflow
lexical authorization or physical settlement. R03/R05/R07 and final-head hosted
qualification remain separate gates.
