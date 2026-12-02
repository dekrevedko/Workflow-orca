# R03 four-barrier correspondence candidate

Source review found ReportLeaseBarrierAsync reports default partition and derives
governance version from max ticket generation rather than the aggregate head.
The R01 GrantAndReplay probe at source5c48add8 plus current tests independently
printed actual partition atomic-01a22b45801f7393a38a8734f884a583/head2 versus
reported default/1 in R01-inmemory-hardened2 native output. This is a current
barrier-fact discrepancy against durable-runtime certification requirements, not
a proven runtime reservation violation. R03 must add a direct regression for all
four post-commit cuts and review the authoritative metadata design before repair.
R01 single-commit/replay assertions use independent provider heads.
