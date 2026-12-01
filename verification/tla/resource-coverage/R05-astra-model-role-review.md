# R05 experiment-role successor

Astra 6.2 formal peer APPROVES the exact four-file successor recorded in
`probes/R05/model-role-successor.json`. This is a same-authoring-session technical
review; it grants no outside-session acceptance or passing credit at a new tree.

At clean 7d82dd4d all 37 native outcomes, 91 runtime rows, fourteen source faults
and their 28 passing flanks completed. The model manifest nevertheless mislabeled
LeaseDispatchReuseWitness as a witness. Its actual Fault="ReuseWitness" and
Goal="None" enable an unsafe second claim, and the native trace correctly violates
NoFreshReuse. The raw old manifest therefore has 1 normal / 11 mutation / 18 witness
rows; the semantic experiments are 1 / 12 / 17. Earlier design-review count wording
describes the semantic experiments and does not repair the historical raw label.
That exact old proof remains attributed to 7d82dd4d.

The successor changes only that kind, its model-inventory/consumer pin, role
preflight and README. No TLA action, cfg, production or test behavior changes.
All thirty configs were independently classified from actual Fault/Goal constants.
The preflight now requires explicit constants and their correct role plus the
exact 1 / 12 / 17 set before launching TLC.

Approved after hashes:

- profiles.json: 3fc7f77bf01b479cd2e4c212fcca2b142017e2b450c894a5d873f9102c29f521
- model inventory: 1ad93e647c8911ace1f90e09e55d441aed8592483135e1bc644f2b8e41be9bbd
- qualifier: e6ecc95b60b747d2718accbd3691136b88d0dfea1c1d91d5162a2fbd270c637a
- README: 9e9a5ea7b43c189ed4d7416a27e1227a61013abdd4f530ba24f59b4394768ef0

Fresh clean 37/91/14 qualification, negative candidate checks, current regression,
package and guard evidence will be run at this successor. No whole-tree result is
carried forward from 7d82dd4d. Final R08 actual-head hosted qualification remains open.
