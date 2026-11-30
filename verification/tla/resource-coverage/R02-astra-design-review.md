# R02 design gate

Verdict: Astra6.2 inventory, formal and provider reviewers approve implementation
under the corrected R02 design. Reviews are same-session technical peers, not
merge/outside approval or execution evidence.

Inventory independently confirmed four preexisting ResourceResize native names in
each SQL provider and none in InMemory; reuse those8, introduce16 distinct names.
The simple single-pool Section7 debt/replay/creation anchors are already compiled.
New rows add mixed-pool identity, queue preservation and cross-pool/historical
receipt discriminators. Modern recorded receipts retain original snapshots; legacy
fallback remains R07.

Providers approved real-actor/bootstrap separation, exact all-pool accounting,
distinct deadlines/mark cuts, original immutable tuples versus mutable flags,
operation-only/capacity-only conflicts, and the before-retry release-winner cut.
Direct store release and paused preactivation fixtures qualify governance
transitions; R03/R05 own lexical authorization and physical settlement.

Formal reviewer approved a separate bounded DebtSpec within the existing module,
using existing variables to avoid broadening old10 searches. Required witnesses
cover debt1 -> debt0 with no free X -> release+complete promotions, stale shrink
reject/retry without resurrecting H, and historical opA replay after opB plus
independent pool/capacity conflicts. OldNeedsRelease is a no-drain algorithm control
under existing fairness, not fairness removal; accept its plural PROPERTIES only
when it declares the sole expected property and yields actual native13 lasso.

The actual missing new workflow/area-plan source input requires an independently
reviewed six-module capture successor, current auth/HiddenBudget proof and actual
manifest inclusion. Immutable R01/older evidence stays at its original identity.

Corrected design SHA256: `960d1b5e14b0ee3d1132754e4fceeeeb2e0f0821c8f7ccdc20cd46d0cf01a4be`.

No R02 product defect, implementation or passing experiment is established by
this design review. Next: commit design, capture fresh parent10-profile baseline,
then implement the scoped gaps, review and qualify the committed source.
