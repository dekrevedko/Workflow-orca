# R01 implementation/source checkpoint review

Verdict: Astra 6.2 inventory, formal and provider reviewers approve implementation
source for a coherent checkpoint. These are commissioned same-session technical
reviews; final clean-source runtime/model/control evidence and hosted CI are pending.

Eight distinct authored-occurrence schedules cover whole mixed-pool X1/Y2 grants,
read-only prepublication replay, shortage/no partial debit with retained FIFO tail,
immediate and queued owner fences, two-live promotion, loss of only the second
selected owner through release/resize and independent governance CAS loss/retry.
Three selected providers share actual workflow/governance state across actors;
InMemory explicitly shares both backing stores. Actual provider append attempts
are inspected before automatic retry through both guarded and unguarded routes.
Fresh head payload/version, returned conflict ActualVersion, exact ticket tuples,
body counts and management Get/List projections are separate assertions.

Development results: eight InMemory rows pass; earlier relational eight-per-provider
runs predate hardening and are not final qualification. Eight actual source mutations
failed at intended state/whole-set assertions with sixteen positive flanks, binary
patches, reverse checks and exact restoration. Final harness now also requires each
unique named native error discriminator; repeat it on the committed source.

The corrected finite module has17 profiles (1 safety,8 mutation,8 witness). Normal
dev search completed1900 distinct states with0 queued. An initially false
second-owner kill was rejected and corrected to retain H, close only selected T
and commit the unsafe T grant. Separate grant/queue mutations, persisted blocked
head and read-only rejection witnesses prevent alternate-path credit. This module
abstracts concrete identity by (pool,generation); C# checks concrete identities.
No mutable resize capacity, resize-operation binding or unbounded progress proof
is attributed to the new model. Runtime and legacy resize coverage own those seams.

Formal review separately approved the source-capture successor from
d1c2c60129fdba61df0d9d07f9750e65dd83aa289d5b2fdc324e275e170c32e7 to
d796f69fe37a5da8dd2d0e5a00c740cb5aa3c5d13566575d3d1ab13be1670bad.
Only MultiPoolAdmission closure/declared inputs changed; execution/classification
outside that region is byte-identical. Historical D07 records remain unchanged.
Current authentication and HiddenBudget rejection passed in the49-check validator.
Actual17-config closure is pinned9c0f7d2d78add4f2a09096849a4a75c474ba1c7ed18a83557f276eb464192da0.

The workflow selects the actual PR head or dispatch SHA and records checkout/tree
identities before three lanes. R08 will extend area-wide qualification and require
observed hosted success on the final actual branch head. No product source changed.
R03 separately tracks the independently observed barrier partition/governance-version
metadata discrepancy; it receives no R01 repair or completion credit.

Exact source identities approved before final qualification:

- `tests/OrcaCore.ProviderCertification/DurableResourceGrantRaceCertification.AtomicAdmission.cs`: `b0fb2eea1b978fb26ea1329a3ca5f37f18e138f97304a680b069637230e547b0`
- `verification/tla/resource-coverage/R01-runtime-inventory.json`: `34cea271a671ef0f599c41317087d650d69dc3418ff4e49a7a9b217138787d16`
- `verification/tla/multi-pool-admission/MultiPoolAdmission.tla`: `655f8f2fe8185b16ab350086f0a56419a33c544a3833765e5a820d85e98d4902`
- `verification/tla/multi-pool-admission/profiles.json`: `d9832eb80fdef7e61208435abc488ba10f9f332ddff3f48fa09360563bb84d2a`
- `scripts/verification/Invoke-ResourceAdmissionQualification.ps1`: `f5f91e31625c696e8c63d3aa8e6ce4eadfbf65e19227ed2abbbe4f57e41a54af`
- `scripts/verification/test_resource_admission_controls.py`: `276b3c6ba416d3413809c242ada07bbf0ee07c2bb22458a166e9be44a49b33b0`
- `.github/workflows/resource-governance.yml`: `c5a96e282c3984c3977aac5d9c6f7923722e987d343b3de32bdcfbab06cd42fe`

The control-script identity reflects only removal of the duplicate pin assertion,
explicitly approved by both reviewers as editorial.

The workflow final line was normalized from CRLF to LF after diff-check rejected
that single line-ending byte; YAML content and routing are identical.
