# Ephemeral public structured joins

Question: can arbitrary child completion order, parked item admission, or a
serialized ancestor terminal turn produce an early, reordered or repeated join?

The model covers accepted root `Parallel`/`ForEach` WhenAll and WhenAllOutcomes.
Eight safety searches use two fixed branches under one path token, three indexed
items under one/two admission slots, and the empty snapshot, under both policies.
Ten ordered witnesses and six independent-property mutations challenge the frame.
Run the checksum-pinned common runner:

```powershell
./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory verification/tla/ephemeral-structured-join -ModuleName EphemeralStructuredJoin
```

There is no fairness or progress assertion. An admitted item may depend on pending
work and remain parked forever. Path tokens and admission slots are separate;
business bodies remain cooperative within one instance. All fixed branches exist
at entry. ForEach admits an indexed prefix and retains a parked item's slot.
Finish records one outcome, refills and evaluates the final join in one lane turn.
Merge is synchronous; its last-child boundary has no external scheduling gap.
The model's terminal fence is the committed ancestor turn, not invocation of the
public cancellation API. Its earlier off-lane signal is exercised separately by
the runtime T02 schedules. Physical bodies/callbacks and host settlement compose
with E01–E04; logical fencing does not assert physical completion.

`StructuredJoinContract` derives expectations from child identity/status and the
authored index sequence, independently of the transition's chosen output order.
The callback fault action abstracts a precommit return-projector boundary, rather
than an ordinary failed child. Codec and exception identity remain value-level
runtime checks. Internal WhenFirst/WhenAny/FailFast receive no public credit.

See [source crosswalk](crosswalk.md), [approved design](../ephemeral-coverage/E05-structured-join-test-design.md)
and [case evidence](../ephemeral-coverage/E05-implementation-evidence.md).
