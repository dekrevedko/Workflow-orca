# Ephemeral continuation commit boundaries

This finite fragment checks compensation before a continuation commits, preservation
after a commit, exceptional timeout reservation release, and internal manual timer
batch cancellation. Run all profiles with the checksum-pinned common runner:

```powershell
./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory verification/tla/ephemeral-continuation -ModuleName EphemeralContinuation
```

Nine independent safety searches use two successive registration generations, one
captured old callback, one retained sibling, one selected irreversible authored site,
and a two-timer batch. Fifteen reachable witnesses and eighteen mutations challenge
the assumptions and independent contract. There is no fairness or external progress
claim. Waiting or arbitrary user execution can remain suspended indefinitely.

The Attempt, Child, Merge and Event modes select different source commit sites; the
counter measures re-execution of that selected site, not all work in a workflow.
Timeout outcome ordering and ForEach admission compose with E05 and direct E06
runtime rows. Values, metadata, payloads and exception identity are runtime evidence.
Captured callbacks may remain after compensation; active service registrations,
adapter maps and wait reservations may not. Faults before commit can rewind; ordinary
accepted faults after commit return Failed normally, while propagated cancellation
exercises the exceptional outer restore fence. Host stop can precede signalling the
linked body token. The model explicitly admits that cut.

Batch transitions track scheduled identities, outstanding claims, actual snapshot
enumeration and physical body calls separately. Before-admission cancellation leaves
both timers for a fresh dispatcher; cancellation after the first callback returns
leaves exactly the second. Uncancelled batches drain their remaining original claim.
Internal observer cancellation does not imply workflow cancellation. Observer-hook
faults outside the guarded callback loop are outside this fragment.

See [source crosswalk](crosswalk.md), [reviewed design](../ephemeral-coverage/E06-wait-timer-test-design.md)
and the case evidence for actual runtime and historical wait-pilot qualifications.
