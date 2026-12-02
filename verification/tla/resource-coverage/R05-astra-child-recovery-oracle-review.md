# R05 standalone child recovery oracle

Astra 6.2 inventory and provider peers APPROVE this exact tests-only successor in
the same-authoring-session. The source is
`tests/OrcaCore.ProviderCertification/DurableResourceLeaseBarrierCertificationTests.MissingObligation.cs`,
SHA256 `77e3fb2a6ded0c1ad758ad054d18e08eea733b1c6c8326251d998b1a9fd3e459`.

The frozen d00de1ad primary 37-profile, 91-row and 14-control lanes passed, as did
143 R03 regression rows and 33 deadline/throttle rows. Its broader ordinary run
was 269/270: this one fixture still required clean release after interrupting the
native admission acknowledgement and constructing a fresh runtime. That old run
remains red; it is not promoted to passing by this successor.

The original body never entered. Persisted AttemptInFlight cannot prove that to
the new runtime, so successful recovery must retain ambiguity at lexical exit.
Only admittedItem=true/removeObligation=false changes its settlement oracle. The
pre-admission clean release and both missing-obligation Poison cases keep their
original assertions.

The affected row retains exact scoped and outside invocations, step completion
and Completed status, then proves the complete original child is Quarantined, its
prior Released parent is unchanged, and the original ticket has no early release
or receipt. The fixture's LeasedStep returns a completed ValueTask, and the full
drive has joined; no external actor exists. Its trusted confirmation then proves
the full original receipt, Released child/accepted ID and one management position
event. AlreadyConfirmed preserves checkpoint W/payload, history, pool and receipt.

Fresh four-row development TRX SHA256
`1c028e51737e959a296bae89aac418d9797bc5cd4a65b065cabb7d0ad548e54c`
has four distinct passes and all sixteen counters consistent. The native trace
records Quarantined at W20 and Released at W21. Two earlier compile-only drafts
are uncredited. This is in-process standalone InMemory acknowledgement-loss
evidence, not process-death, SQL or external-job qualification. The integrated
source target still requires its own complete qualification.
