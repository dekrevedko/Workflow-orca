# D03 formal design/source candidate review

APPROVE bounded formal design and source candidate for freeze. Commissioned Astra 6.2 `astra_d01_review`, 2026-11-28, same-authoring-session technical review. The final candidate includes the requested independent count oracle, live replacement claim property, bounded mixed wake/bookkeeping suffix and separate destructive reset fragment. Implementation/evidence qualification is not inferred from this design approval.

- `verification/tla/durable-continuation-overlap/ContinuationOverlap.tla`: `974f8d0e596b5ce8a492d344a033f31a54f80feba3babc2e4dd91ddd6189ccad`
- `verification/tla/durable-continuation-origin/ContinuationOrigin.tla`: `2925f63fb112fc38998219aed979b44690d7ab0ad85cc2445b1742ddb65a3639`
- `verification/tla/durable-continuation-reset/ContinuationReset.tla`: `4acb00e6d609ea5f45a21c79daa5e47ea19ae0ef4203bd54ed0bbfae5b3fabab`
- `verification/tla/durable-continuation-lease/NoFairness.cfg`: `a088783409b439bc875794ed866a6d3685f69ea5102aa6a9b106dc9373eba263`

The overlap mutation removes only stream CAS; positive attempt/state marking stays enabled. Failure origin independently requires current/own faults to count once, incumbent bookkeeping to accumulate twice and a newer generation/mixed suffix to retain its own count. RejectBookkeeping and SkipOwnObservation challenge those positive obligations separately. Reset models replacement before coherent read or between read/conditional append, keeps provider CAS enabled and requires both preservation of replacement failure and actual clearing of a legitimate old failure. NoFairness uses original Spec with sole EventuallySettled and end-of-search temporal checking. The original global WF(Step) is not per-worker scheduler fairness.

Current exact set:7+9+11+15+3+6+3=54. Runtime scopes remain separately checked: thresholds1/3, all40 command-observation sites, own-progress helpers, before/after reply cuts, unknown origin and native provider receipts. No JSON, arbitrary multi-step history or exactly-once physical effects are modeled. Final runtime/provider/control/model/package evidence review is still required.
