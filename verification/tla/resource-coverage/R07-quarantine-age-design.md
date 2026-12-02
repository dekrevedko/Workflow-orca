# R07 next tests-only case: stable quarantine entry time

After the phase-integrity checkpoint, add QuarantineAge to the three selected
provider wrappers (three native rows, current27 to30). This is a tests-only gate;
no timestamp/API/wire repair is approved here. The full provisional target stays
13 provider schedules/96 total native rows.

Reuse the real R05/R06 failed-child physical lifecycle: one actual protected child
invocation, controlled deadline, cancellation observed, physical Task returned and
joined, native failed child/Q, parent and successful sibling still able to merge.
Use the post-native-commit observer to capture the FIRST actual Q transition's
event occurrence time and W, without stopping the physical Task. Pause the original
actor after the failed child is natively published, as in the qualified R06 live
fixture. Require no live child Task, original full held X/Y, no receipt, no rival
grant and parent not completed. This is one joined physical invocation, not a
zero-body fixture or external-resource stop/fencing proof.

Query Q by token through Get and exhausted Outstanding while paused; capture its
entry time, full original identity/group and public snapshots. Advance only the
controlled clock by five minutes. A fresh runtime with the actual registered body/
merge handlers completes the independent parent merge and AfterMerge once while
retaining Q/capacity. Require completed parent, unchanged G/original held identities,
blocked rival, no confirmation and no second physical invocation. Observe actual
later W/version/projected UpdatedAt and the native parent events independently.

Query Q from both an existing and a cold root. QuarantinedAt must still equal the
first native Q transition time, not the later parent update. The first returned
snapshot remains detached. Assert/log exact W/CP/G/history before/after each query;
reads do not repair or drive anything. Resume/join the original paused actor in
finally and prove merge/AfterMerge/physical counts remain single after the positive
successor. The initial expected red stops later credit as usual.

If reproduced, propose separately a nullable checkpoint timestamp set only on the
transition into Q, preserved through parent/retry/terminal copies, with old Q records
remaining explicitly unknown. It is a logical transition timestamp, not physical
database commit time or dispatch/lease authority. A public Runtime.Protocol DTO
member and exact API-baseline addition need their own concrete additive wire/API
gate before production. Prefer omitting a null field to preserve older serialization.

Required later compatibility proof: retain an actual pre-member serializer binary,
show it reads a new payload without the field in its reflected shape, and show new
readers accept genuine absent-field old Q as unknown through later W progress.
An old writer may drop new observational metadata; a new reader must report unknown
instead of inventing a later timestamp. Never fill an already-Q legacy null from
the current projection update. Validate every actual current Q-entry writer and
preserve original R05/R06 passing oracles before reviewing timestamp-aware successors.

Reachable controls after the native red: use workflow UpdatedAt for diagnostics,
omit first-entry stamping, overwrite entry on unrelated parent progress, invent a
legacy timestamp, or reject/lose the additive wire field. Exact controls depend on
the approved concrete design; no new ordering model is proposed for metadata only.
Other R07 cases/current full qualification and final installed/hosted R08 stay open.
