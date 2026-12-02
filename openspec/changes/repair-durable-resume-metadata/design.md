## Context

D00 froze source80bb8234 (product/model tree inherited from8e49d57b) and approved
the D01 test plan. This is G1/G2's proposed implementation contract, before product
source. Mastered1caad9 is integrated at f31435ad. PR #50 changes SQL Server support
wording/package validation only; durable metadata writers and serialization are
unchanged from the old capture. SQL Server remains a required real correctness
lane despite its experimental support tier. The owner authorized sequential D01–D07 on
this branch and requested Astra6.2 technical review. Those commissioned agents
share this authoring session and do not constitute external owner signoff.

The active contract owner is reshape-developer-facing-interfaces, including its
typed step, explicit wire identity and wait compatibility rules. E06 supplies
the shared CausationEventId getter but its durable factory still discards cause.
Both match writers replace original occurrence with command match time. The
positive-backoff retry branch clears the fiber reference without consuming its
pending aggregate record.

## Goals / Non-Goals

**Goals:** preserve original metadata through both writers and persistence paths;
strict awaited payload checking after cold process replacement; deterministic old
data behavior; exact atomic positive-backoff consumption; current deterministic
and real-provider proof with accurate API/review/qualification scope.

**Non-Goals:** a public descriptor registry or reconstructed generic descriptor
instance; arbitrary AssemblyLoadContext Type-object equality, assembly/plugin
loading, binary/CLR rename upgrade compatibility, mixed writers/readers, new SQL
schema, new envelope public member, native support, exactly-once physical work,
or the separately planned resource-governance/DAG areas.

## Decisions

### G1: separate original envelope fields from matched fact fields

Add optional `DateTimeOffset? OriginalOccurredAt` and
`EventId? OriginalCausationEventId` to WorkflowWaitMatchedEvent,
DurablePendingResume and CheckpointPendingResume. Preserve existing positional
constructors. Both buffered-registration and active-wait delivery writers set
the new fields from their accepted normalized envelope. Fact EventId, CommandId,
CausationId and OccurredAt keep their existing match/commit meanings.

DurableWaitState.Apply, CreateCheckpointPendingResumes and aggregate checkpoint
load mappings carry both fields. The driver chooses OriginalOccurredAt when
present, otherwise the stored MatchedAt, and passes original cause to the shared
envelope's existing six-argument behavior through a new strict internal overload.
No fallback reads the current clock. Default/nonvalid occurrence cannot create a
valid envelope. Kernel matches have no original inbound metadata and retain the
registered wait's name/version/correlation plus stored match time and null cause.

Public persisted DTOs gain four optional properties (two matched-fact, two pending
checkpoint). No existing constructor is removed. Event source-generated metadata,
PostgreSQL runtime-state JSON context, SQL Server JSON state document and InMemory
detached clones must all be exercised. Providers already store these objects in
JSON; no SQL columns or migration digests change.

### G2: verifier lives with the exact owned obligation

Add one optional `string? PayloadTypeBinding` to DurableOwnedObligationState.
RegisterOwnedWaitAsync records the actual supplied descriptor's binding on the
new wait obligation, including a typed descriptor passed through nongeneric
StepResult.WaitForEvent. The wait-registration execution envelope commits that
obligation before external matching. Buffered registration commits the same
envelope with match/inbox application. ReconcilePendingResumes uses record copies
which preserve the binding while changing the obligation kind. Delay, budget,
admission and throttle checkpoints retain it until the exact wait is consumed.

TakeResumedEvent uses the exact wait-id obligation already used for authored
descriptor recovery. For structural waits, compare a present saved proof with the
trusted compiled descriptor; disagreement is an integrity/contract failure. An
absent legacy proof can be derived from that exact authored descriptor. Do not
search a plan by name/version or use another wait's proof. Dynamic waits use the
saved obligation proof; absence cannot be guessed from inbound data or payload.

This avoids adding a reverse catalog and avoids duplicating proof into active-wait
and matched records. It requires explicit tests establishing real execution's
ownership/envelope invariant on all replay and checkpoint cuts. If that invariant
does not hold, stop the implementation slice, amend this design and re-review.

### Nominal binding format and compatibility

An internal shared helper encodes a payloadless marker
`orcacore-resume-payload-v1:none`, or a typed marker
`orcacore-resume-payload-v1:` followed by lowercase SHA-256 of the UTF-8
AssemblyQualifiedName of the closed awaited payload type. Reject a missing type
identity at registration. The full constructed/generic type's nominal identity
includes its element/argument identities through that .NET representation.

This is a nominal deployed value-type verifier, not exact Type identity across
arbitrary load contexts, a structural JSON schema, a security boundary or a binary
compatibility proof. Two independently loaded Types with the same nominal identity
have the same verifier. It is never used for wire route, correlation, event ID,
inbox fingerprint, definition identity or dispatch lookup. CLR/assembly rename
does not change explicit wire identity, but a changed nominal payload binding
cannot silently consume an old wait's payload. Matching application/runtime type
identities are the supported restart deployment; upgrades require a separately
qualified migration/drain policy. No Type.GetType, Assembly.Load, scanning or
MakeGenericType recovery is introduced.

Malformed, unknown-version or otherwise invalid present markers are rejected,
not interpreted as legacy absence. A valid proof conflicting with an authored
descriptor also rejects. Null means an old record lacks proof; the payloadless
marker is distinct from that unknown state.

### Strict durable materialization, shared envelope compatibility

Keep the existing five/six-argument internal envelope constructors and their
ephemeral semantics. Add a strict internal durable construction path with a
binding marker and an explicit strict-mode flag. EventContract continues to expose
the stable name/version descriptor; the durable dynamic path does not promise its
generic runtime subclass. GetPayload first checks requested name/version, preserves
the no-payload exception for empty bytes, then in strict mode checks the nominal
proof before invoking the fixed codec. Wrong typed descriptor with JSON-compatible
bytes rejects. A payloadless wait matched by same-route typed ingress does not
authorize those bytes. Unknown legacy dynamic proof fails closed before codec.

Structural legacy typed waits can use the exact authored descriptor. Legacy dynamic
active/pending waits with no proof cannot safely materialize typed data and must
be drained using the compatible pre-upgrade build. Metadata can still be inspected;
no original cause/time is fabricated. Empty payload/kernel controls remain valid.
This is a deliberate compatibility/behavior change and must be named in §13.4 and
prerelease notes, not hidden behind an additive-DTO label.

### Positive-backoff consumption

Add optional ConsumedResumeWaitIds (default empty) to ScheduleTimerCommand, as an
explicit command input consistent with existing yield/continuation commands.
The positive-backoff branch supplies the exact consumed ID. Its handler emits
the resume-consumed fact and resulting pending cleanup in the same expected-version
batch as timer scheduling and checkpoint. Ordinary Delay callers supply no IDs
and preserve resume context. Duplicate/stale expected-version commands cannot
consume a successor or record another winning consumption.

### Required proof and compact records

Capture genuine old matched-fact, pending checkpoint and execution-envelope bytes
with the pre-change writer before source edits; freeze their hashes and capture
command/source revision. A scratch capture helper is evidence tooling, not a new
public consumer. Add independent red regressions next, before repair.

Implement all D00 T01–T09 families, including the16-row InMemory matrix, compatible
wrong-type controls, no premature Delay/admission/throttle consumption, both retry
backoffs, original-vs-outbound cause, old/kernel fallback, malformed/conflicting
proofs and four explicit PostgreSQL/SQL Server cold-process cases. An actually
dynamic descriptor must be absent from structural waits and Publish. Cold workers
cannot prime a cache. Initial expected failures must identify the intended value
or pending-state assertion; no compilation/serialization/timeout substitute.

The existing40 ownership/election model profiles remain at unchanged bounds and
are rerun, including their two sole-property temporal controls. Use deterministic
C# value and journal assertions for the copy/consume defects. Add a formal action
only if an unrepresented competing operation is found. Freeze source, execute
the reviewed positive/negative matrix and full affected suites, and have Astra
review actual evidence before the D01 case commit/closeout.

Keep new evidence compact: one source-manifest/entry index per frozen case, raw
TRXs/logs/configs/old fixtures and relevant changed sources in a compressed packet;
avoid repeating full name tables and full repository source in each JSON. Existing
E00–E08/D00 artifacts remain immutable. Hosted runs and external reviewer policy
are separate facts from local source qualification.

## Risks / Trade-offs

- Legacy dynamic binding is unrecoverable from old data: fail closed and require
  drain/migration, with actual old-byte tests and explicit upgrade notes.
- Nominal identity couples materialization to assembly/type identity: retain wire
  identity separately, qualify fixed-build cold restart, claim no rename/rolling
  compatibility and do not load types from persisted strings.
- Missing obligation could conceal a broken ownership invariant: no name-based
  recovery; prove each checkpoint cut and fail closed when proof is unavailable.
- Shared-envelope changes could affect ephemeral behavior: strict flag is explicit,
  old constructors remain, and full ephemeral/core regression is required.
- Metadata source/fact clocks can be conflated: choose independent constants and
  keep original and match fields separate in tests and persisted records.
- Retry timer changes could consume ordinary Delay context: consumed IDs are an
  explicit default-empty command field and Delay controls are mandatory.
- History guards overlap parallel work: preserve primary checkout, fetch master
  before gates/reviews/commits and at least every30minutes, checkpoint before merge,
  compose approved predecessor projections instead of deleting pins.

## Migration Plan

This is unreleased candidate source. Capture and test old records before repair.
Upgrade only after draining legacy dynamic active/pending typed waits or supplying
a separately qualified migration; run matching new application/runtime assemblies
together. No old-reader, mixed-writer or rolling upgrade qualification is implied.
The table schema remains unchanged; new JSON fields are optional on input but new
guarantees require the new writer. Rollback requires retaining the prior binaries
and original data; old readers do not gain strict metadata guarantees.

## Open Questions

No owner choice is required for the proposed encoding. G1/G2 remain proposed until
Astra technical review approves this exact proposal/spec/design, representation,
old-byte capture and normative/bookkeeping amendment before product source.
External pre-merge review policy (F2) remains the owner's separate decision.
