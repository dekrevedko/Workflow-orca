# R07 retry and hosted pacing tests-only design approval

All three Astra6.2 peers approve revised exact design
94e91a343eae82c15c6f07c0e128c83c2d077da5dc8f47ff88aab494bd3d58f9
after b730c2e2. This is one missing InMemory retry identity plus two provider-neutral
hosted identities, not three per backend. The provisional total becomes93 before
LegacyResizeReplay3. No production/API/wire/model or legacy policy change is approved.

The initial d447 design's public-only pool decorator would silently bypass the
internal scoped reservation closer check. That design is superseded. Keep the
actual selected pool aggregate. Its underlying ordinary+guarded governance store
forwards real native calls; actual empty projection discovery arms exactly the
next expiry LoadLatest failure. Native verification bypasses that observation.
No new product friend or capability is needed. The lone actual sweep service
keeps its real recovery, expiry and statistics path and configured timers.

Timer witnesses bind the one-shot5s delay and20s periodic timer installed at T5,
so successful marking is T25. The native append tag is tickets-review-marked;
original held identity/capacity and the queued rival remain exact. Logger1901
records the controlled failure and1801 successful completion. Cancellation must
settle actual ExecuteTask and dispose its delay timer before fake time advances.
A real watchdog and failure-only fake-time drain keep broken-delay controls from
hanging or replacing the named failure with cleanup timeout.

The retry wrapper registers the actual provider before sharing its concrete native
workflow/governance backing across hosts. It must prove32 independent native
expected-version conflicts, not synthesize conflict returns. Its requests are
unscoped and qualify G contention, not execution of the workflow guard. Re-run
the two existing relational rows when shared assertions/logging change; only the
missing InMemory row is new coverage. The explicit burst stays observational.

These are same-authoring-session design reviews. Implementation, native positive/
control evidence, source freeze and further peer review remain open. Continue
automatically; combined R07 and final installed/actual-HEAD hosted R08 are separate.
