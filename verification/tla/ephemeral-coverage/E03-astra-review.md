# E03 independent implementation and evidence review

**Approved for local bounded qualification on 2026-11-27 by Astra 6.2 (`gpt-6.2-astra`).** I reviewed implementation commit `9c1d8123b5bd0f017f0b9f995de90bf06d1c7b4e`, tree `095783ec432f559ad01343b9f2ffe5f67944a168`, with master `2e1afcc2f70e71e6554074a785984c8ccb64b121` integrated. The separate design approval preceded implementation. The final coverage ledger records E00–E03 complete and E04 next.

I traced the shared-gate debit, zero check, observer-timer take and cleanup-lease acquisition to `EphemeralHostLifetime.Release`. Actual dependency disposal runs outside that gate. The revised model preserves two further source intervals. Timer registration precedes setup-lease disposal. Report-lease disposal can win the stable-zero timer take before the observer's outer finally. The report-zero trace exhibits that ordering. In the instance terminal handoff, publication acquires the handoff while the active owner is held, then cancellation dispatch acquires its successor before predecessor release.

I checked the raw action sequences for all fourteen witnesses and nine model mutations. The three ownership mutations reach Completed with unfinished dispatch demand, an entered callback, or pending timer cleanup. Local-interruption checks use independently recorded per-observer inputs. The precedence trace interrupts an admitted observer before stable zero. The models also distinguish an atomic cached return, direct Open-to-Stopping admission, and a drained fault with a permanent proof obligation.

All six normal TLC searches exhausted their queues with deadlock checks and all seven configured properties passing. Their totals sum to 31,799,838 generated and 5,887,011 distinct states across searches. Every witness and mutation produced exactly its configured invariant violation. I matched the 854 provenance entries at the frozen checkpoint and verified the two model modules and configuration for each of 29 runs against the retained copies.

The entry shutdown baseline passed 135/135. The frozen ephemeral suite passed 609/609, including the exact 141 credited shutdown rows. All 27 selected guards passed. In the production mutation TRXs, both premature-zero rows returned Completed while disposal was blocked, and both observer-finally controls passed. Both early sweep-release rows observed one owner where the two independently held participants required two. I checked the production source bytes after restoration. The ZIP contains 136 entries and 443,335 bytes. I independently checked its SHA-256, entry lengths and digests, ZIP integrity, raw TLC logs and TRX identities against the evidence manifest.

The final Start, Physical and Callback layouts each include a finite timer, two observers and separate fault-disabled and fault-enabled runs. Simultaneous physical work and gated callback entry lie outside these layouts. The model permits the stop worker to return before an existing unit's fence, while the runtime awaits fences for units in its inventory. The pre-instance ownership witness is source-reachable. Qualification covers finite safety and the recorded local executable schedules. Eventual return of external work, fairness and an unbounded composition proof remain outside the result.

| Reviewed closeout artifact | SHA-256 |
|---|---|
| [Implementation report](E03-implementation-evidence.md) | `DF18C6DA4A0E222234F102AECBDC1E2331B92B0D0014AB9E703D8221950BB972` |
| [Evidence manifest](E03-evidence.json) | `FDAE0A93FBDA489D85EBFCC5A58F8C35E0FE0B4B0B820C274016BD1DC23F2ADE` |
| [Source and test crosswalk](../ephemeral-shutdown-quiescence/crosswalk.md) | `CE7855921711D06E9FC31AD48227F457A7E580BCB2A4AA28F16DA2AB4338587F` |
| [Design with completion status](E03-shutdown-quiescence-test-design.md) | `C94D19D9CF8EF8262C9E29861436702E62537FFCDC66E5547871A921D2DC1ABF` |
| [Coverage ledger at E03 closeout](../../../docs/implementation/tla-verification-coverage-plan-2026-11-27.md) | `8D03175C563DC00A40C7E68028FEB69E808ED929337894B0B00903BFD0AB570A` |
| [Portable evidence archive](evidence/2026-11-27-E03.zip) | `E333C3A21B65F7D80B3DF3B00AD76EB1516F23D8D9CED0964362791935CFA990` |
