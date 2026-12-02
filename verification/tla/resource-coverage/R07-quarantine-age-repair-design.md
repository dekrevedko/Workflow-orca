# R07 concrete quarantine timestamp repair gate

Tests-only source tree047ef8ff48ae9f227fbbcc1bb7c5508fecc13da0 on58725195
reproduces three named native reds. The immutable baseline JSON is4,354bytes/
SHA256 c5f2c84e44a44550f7fbe5d7e8f9901db510498e294548d060026b31f9748157;
archive50,495bytes/SHA256
c0b04eab878bea9b10b9a74485a945e25a78e7a8901abaf860945ad5b751f0d4,
14payloads plus manifest. Read this gate with R07-quarantine-age-design.md.

## Product, API and wire delta

Add exactly one nullable DateTimeOffset? LeaseQuarantinedAt init property to public
Runtime.Protocol DurableOwnedObligationState, with property-local
JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull). Source-generated Web JSON
name is leaseQuarantinedAt. Preserve envelope format2/content type and SQL schemas.
Only the Runtime.Protocol API fixture gains that property (and emitted attribute
if the repository reference-assembly formatter includes it). Recapture from actual
current reference/package assembly. Existing public diagnostic signature unchanged.
This is an additive public API and observable behavior change, not tests alone.

Timestamp means the winning quarantine command's logical occurrence time. It is
not provider commit wall time, release/dispatch authority, fencing or external stop
proof. Stamp only non-Q to Q, preserve through later parent/retry/terminal/copy and
Released tombstone. Already-Q legacy null must remain unknown; never backfill from
projection UpdatedAt, current clock, another obligation, or later history guess.
Non-Q public diagnostics expose null; Q diagnostics use only this stored member.

## Complete writer and clock propagation audit

Four actual Q assignment sites:
- Executor.cs ambiguous lexical exit: capture one transitionAt before assignment,
  pass it through its terminal cleanup and DurableStepCompletedCommand.
- Utilities.cs RemoveTerminalFiberObligations: accept explicit occurredAt for
  AmbiguousHeld-to-Q only. Eight callers each sample one transitionAt and use it
  both in cleanup and the actual command: Executor.cs lexical exit/failure;
  Initialization.cs failed admitted step (both child/root branches);
  Limits.cs branch return/limit failure; Scopes.cs failed join/failed merge;
  Terminals.cs Complete. Preserve all existing event/authority decisions.
- Terminals.cs QuarantineCapacityReservations: accept occurredAt; caller uses the
  existing top-loop now. Pass the SAME value into TimeoutWorkflowAsync and its
  DurableTimeoutCommand. The other ControlFlow timeout caller has no envelope;
  allow it to sample once normally without changing its timeout policy.
- Processor.cs CreateTerminalLifecycleCommandAsync: use existing requestedAt,
  only the held/review/ambiguous branch; existing Q branch returns unchanged.

No central generic checkpoint backfill hook. An uncommitted expected-W proposal
may carry a proposed time, but only the successfully appended checkpoint is fact.
Native expected-W reload/replay preserves the winning checkpoint's member.

## Evidence and oracle successor gates

Preserve original R05 native95 and R06 native33 passing outputs before changing
DTO/comparison oracles. Update exact JSON comparisons only for this new metadata,
keeping every other field exact and deriving expected time independently from the
actual first transition event/journal, not from the value under test. If expected
original already Q, preserve its null/value. Specific comparison sites include
SettlementCertification.Schedules, SettlementProcessCertification.Controller and
DurableResourceLeaseBarrierCertificationTests.MissingObligation. Preserve confirmed
tombstone's independently observed Q timestamp. Repeat all95/33 native successors,
including genuine provider/process cuts and strict sixteen counters.

Run native Age three rows/whole current management30. Add legacy absent-field Q
with real later W/parent progress, explicit null, cold read, readonly queries and
new-to-new exact tick roundtrip. Preserve a genuine pre-member-produced Q payload
and a pinned pre-member protocol DLL (b706284ae232c20b7e4f5c398bde2ecea21c8985436b4c2c6e742f6cf5040daf)
and independent worker that reflects the member absent, reads a NEW populated
payload via old source-generated Deserialize, preserves occurrence/group/phase and
rewrites dropping only the field. Current reader accepts rewritten/genuine old
missing field and keeps public time unknown across later saves. Record actual
old worker path/hash/MVID; do not reuse an ALC that resolves protocol from Default.
Null-field omission preserves unrelated old serialization shape.

Exercise all four writer families using actual native schedules and compare stamp
with the actual first committed transition event, including failed expected-W
proposals where reachable. Source faults: old projection-time diagnostic, omitted
first-entry stamp, overwritten time on parent progress, fabricated legacy time,
and rejection/loss of additive field. Use exact named kill with passing flanks.
No new ordering model for metadata; no actual meter-export claim (legacy unknown
age currently maps to zero). Full R07 current inventories/pins/packages/API/spec/
guards/regressions/36 inherited model profiles remain required, followed by final
R08 installed provider and actual final-HEAD hosted qualification.
