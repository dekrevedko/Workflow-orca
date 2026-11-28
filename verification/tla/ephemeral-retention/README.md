# Ephemeral retention eligibility

This fragment isolates the remaining interaction between physical settlement,
query pins, sample/stamp order, age/count selection and cleanup outside the gate.
Run the pinned common runner:

```powershell
./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory verification/tla/ephemeral-retention -ModuleName EphemeralRetentionEligibility
```

Three normal profiles cover Age, capacity-one Count, and Combined enforcement.
The bound is two already accepted IDs, one physical owner and one pin cycle per
ID, one timestamp sample per ID, clock ticks0..3 and expiry threshold2. Count
factors out irrelevant clock order. Receipt publication is atomic with the first
terminal/last-physical-return state; retention sampling and stamp commit can lag.
Manual selection can win before a stamp. The model does not assert a total live
instance or memory bound: pinned and physically unsettled instances are excluded
from the eligible count. Unpin preserves the original sample and stamp ordinal.

Enforcement uses a fresh clock sample and selects age victims before count victims
in one gate action. The implementation permits a stale outside-gate enforcement
sample; timestamp wrap, rounding, delayed samples, repeated samples and numerical
index bookkeeping retain their actual C# test coverage. No claim about that
arithmetic follows from this small clock domain.

The independent contract computes victims from pre-state physical/pin facts and
historical ordinal order, then checks the actual retired and pending-cleanup sets.
Every retired ID belongs to exactly one of pending or completed cleanup, with one
cleanup invocation. Ten passive witness observers require the stated action order;
they change no scheduling or ownership rules. Eleven mutations challenge selection
eligibility, age/count order, ordinal preservation, receipts and actual set effects.
The physical/pin mutations challenge enforcement, while manual eligibility remains
intact. Mandatory bookkeeping enabledness is checked separately from witnesses.

There is no fairness or guaranteed external return/cleanup progress assertion.
The existing start model separately qualifies conditional caller settlement;
the existing retirement model checks exact old/replacement binding decisions.
The new three-generation runtime row connects their identity frame to real timer
handles, per-instance event ledgers and passive receipts over two reuse cycles.
Public authoring is exercised; live routing uses the existing internal bridge.

See [source crosswalk](crosswalk.md) and [reviewed design](../ephemeral-coverage/E07-start-retention-test-design.md).
