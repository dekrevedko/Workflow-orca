# E03 independent design review

**Approved for implementation, 2026-11-27, by Astra 6.2 (`gpt-6.2-astra`).**
I reviewed the design on `codex/ephemeral-tla-coverage-plan` at
`df566d961ad463fa139fae4f851d74ceaebca864`, with master
`2e1afcc2f70e71e6554074a785984c8ccb64b121` integrated. The reviewed
[design](E03-shutdown-quiescence-test-design.md) has SHA-256
`F981C3CB6E4EFDD622D444B5235D7E6FA0C64750AC2BB590E4B70546569B878F`.
The design was the only working-tree addition when I checked this revision.

I traced start admission, lane initialization, provisionally owned publication,
acceptance, and the independent stop-worker inventory. A running Init may still
need the host after the inventory finishes. I traced the entered retention sweep,
the terminal cancellation handoff, and both paths that take an observation timer.
The final release must decrement the ledger and either acquire timer-cleanup
ownership or set done inside the same gate. Timer disposal runs outside the gate.
Separately recorded work demand can reveal premature completion when a model
mutation drops one of these leases.

The revised design resolves three review findings. It permits a faulted resting
state after the permanent sentinel becomes the only owner and observer work drains.
It binds the terminal handoff to `SignalTerminal` and `DispatchCancellation`, with
the predecessor held through successor acquisition. Its retention-sweep control
compares two independently blocked owners against the captured count of two, then
observes a count of one after the stop worker releases. Those cuts discriminate
early callback release without depending on task scheduling speed.

Approval covers the finite safety design and six proposed executable schedules.
Existing shutdown tests supply the credited integration coverage. Uncooperative
work can keep a real join incomplete indefinitely. The checked implementation,
mutation traces, compiled outcomes and evidence require a separate review.
