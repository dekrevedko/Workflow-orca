## Unreleased — SQL Server write failure diagnostics

SQL Server writes now preserve a native SQL exception from the acquired
transaction body when transaction or connection cleanup also fails. The original
exception object and stack remain visible. When the diagnostic slot is available,
cleanup attempts and secondary errors are attached under
`OrcaCore.SqlServer.DocumentWriteCleanup.v1` in its `Data`.
Acquisition failures, cancellation, domain failures and standalone cleanup failures
retain their existing exception precedence. This affects workflow, pool and
governance writes. It adds no automatic retry or commit-outcome guarantee.

## Unreleased — DAG recovery and durable snapshot origin

DAG reconciliation now retains an integrity fault when an already joined child's
authoritative terminal result contradicts its saved join. Native admission version
and turn-fence rejections return their defined retry outcomes; prepared input
remains bound to its issuing coordinator across supported retries.

Durable workflow snapshots derive StartedAt from the committed workflow start.
Resume, cancellation and an already stale projection no longer move that public
origin time. After a successful history read, the handle reuses the validated
origin while checking the current projection on each snapshot request. Concurrent
first requests can each read history, and failed reads can retry.

Raw durable projections now retain the original creation time after checkpoint
recovery and continue-as-new. WorkflowRuntimeCheckpointState adds optional
CreatedAt and UpdatedAt values; all three providers preserve their ticks and
offsets. Older or partially populated checkpoints recover both dates from the
retained committed prefix through their captured version. Current checkpoints
keep the normal checkpoint-and-suffix read path. Opening a handle performs no
repair write; the next winning projection write corrects an already drifted
summary. Historical terminal rows without another write are not bulk-migrated.

## Unreleased — durable resource management and recovery views

Resource diagnostics now retain the complete original ticket group when a
lexical cache is partial or empty. Review marks require matching immutable
ownership facts. Unsupported phases and incomplete original evidence fail
visibly instead of becoming a legal but incorrect state.

DurableOwnedObligationState adds nullable LeaseQuarantinedAt. It records the
logical command time of the first quarantine transition and survives later
parent workflow writes. It is not a storage commit clock or release authority.
Older records without this value retain an unknown quarantine time.

Pool snapshots include future, unmarked held-ticket review deadlines. Recorded
resize responses retain their original values, including older deadline rules.
Legacy resize records may lack their original response. Exact replay preserves
that response when the latest committed state proves it; otherwise it reports
that the original response is unavailable and leaves state unchanged. Current
reads, fresh resize IDs and known changed-intent conflicts remain available.

These are runtime and compatibility changes. Their bounded native, process and
formal qualification limits are recorded in the resource verification plan;
combined local and final actual-head hosted qualification remain in progress.

## Unreleased — durable stop-confirmation evidence

Durable stop confirmation now validates the complete original workflow grant
independently of a partial or empty cached ticket list. A matching retained receipt
repairs the full released ticket projection and preserves the winning confirmation
identity across concurrent workflow changes. Malformed or mismatched evidence
keeps a detached child quarantined while healthy parent work can still complete.
Ticket identity includes the acquisition time, expiry time and review deadline.
Review marking remains mutable.

For an unresolved terminal obligation, recovery can read that workflow's retained
journal. It considers only events through the observed checkpoint version. Missing
or ambiguous original evidence leaves quarantine unresolved. Discovery, polling
without a receipt and settled replay do not add full journal reads. These
conformance repairs add no public API or provider SQL schema. Governance
Released/AlreadyConfirmed status continues to describe the provider release
separately from workflow repair.

## Unreleased — durable protected-attempt settlement

Protected durable attempts now retain a host-local, single-use admission witness
through entry and result commit. A recovered in-flight attempt without that local
acknowledgement first persists ambiguity while retaining the original operation,
ordinal, deadline, token and complete resource group. This also applies to older
in-flight records and independent runtimes racing an active invocation. A later
successful retry cannot establish that earlier external work has stopped.

Failed or completed owners retain ambiguous groups as Quarantined in the same
workflow commit, including failed parallel children before parent progression.
Other eligible holders still release normally. Capacity becomes reusable only
after trusted stop confirmation for the exact original group. Cancellation and
termination retire local admission authority; a deadline while waiting for or
holding a transferred step-throttle permit returns that unused permit. A provider
failure during final entry validation remains a provider failure.

These are user-visible conformance repairs. They add no public API, provider SQL
schema or persisted dispatch marker. Local admission does not fence external work
or establish global exactly-once execution. The R03 old-writer upgrade restriction
below still applies. Qualification boundaries are recorded in the resource plan.

## Unreleased — durable resource ownership confirmation

Selected durable resource governance now records the original guarded owner and
reservation positions and commits an idempotent active-owner confirmation before
protected execution, including recovered journalled grants and persisted in-flight
redispatch. Confirmation validates the complete original ticket set; a missing or
replaced ticket retains remaining capacity and cannot cause a new grant for the
same occurrence. Review marks and ambiguous ownership do not establish physical
return or release capacity.

This conformance repair adds a governance write per newly active lease and current
ownership reads before protected execution. It adds private full-state provenance
and confirmation fields without a public API or provider SQL schema change. Old
records lacking those fields retain head-only recovery and receive fresh guarded
confirmation. Invalid present evidence fails closed. Original positions that old
records cannot establish are never invented in diagnostics.

Drain old writers before upgrading. Older writers can discard these additive
private fields and skip the repaired phase; concurrent old/new writers are not a
qualified rolling upgrade. Actual source, provider/process, package and hosted
qualification remain recorded with the resource-governance plan.

## Unreleased — ephemeral cancellation authority

An accepted cancellation request stops admission of later interpreter instructions
before asynchronous linked-token notification has finished. A final business
selector returning or throwing after that request cannot commit Completed or Failed.
Prior committed progress remains, and cancellation still joins physical work and
callbacks before settlement.

If an independent terminal transition settles first in the mutation lane, the
queued cancellation preserves that result and emits no duplicate terminal lifecycle
event. A request already accepted on a live instance continues to report Requested;
a request made after the instance is terminal reports AlreadyTerminal. This changes
no public API or persisted schema and establishes no instantaneous external stop.

## Unreleased — durable failure authority, deadlines and lifecycle dispatch

A stale continuation failure can charge only the committed position that its own
drive observed. Successful older work cannot clear a newer position's failure
state. A step elects its business result or absolute deadline once before result
capture; later serialization or commit delay cannot change that election. Issued
cancellation tokens remain usable until the physical wrapper and cancellation
callbacks have returned. Requested cancellation keeps its own authority.

Host shutdown separates new admission from the bounded drain of admitted work.
An inbox match already prepared when stop begins may commit its Continue; another
host can recover it without a new claim from the stopping admission turn.

Significant committed lifecycle facts now create private, versioned
`workflow-lifecycle-v1` outbox records atomically with workflow state. They include
source fact/command positions and named-step operation/attempt metadata. These are
internal messages delivered through `IMessageDispatcher`; authored workflow events
continue through `IWorkflowEventDispatcher`. PostgreSQL and SQL Server hosts must
register their internal dispatcher before adding the durable engine to dispatch
these records. Without one, the records remain Pending and block maintenance
cleanup until handled. Permanent failures retain stable diagnostics.

The private persisted message kind is a behavior change. It adds no public API or
SQL schema. Missing historical lifecycle rows are not backfilled; this candidate
does not qualify old hosts consuming the new kind, rolling upgrades or a migration
of released stores. Qualification source, installed-package and hosted evidence
are recorded separately in the durable verification plan.

## Unreleased — durable resumed metadata and continuation conformance

The candidate preserves accepted original occurrence and nullable causation through
durable match/replay/checkpoint into the first consuming StepContext, separately
from the matched fact's own time and identity. New dynamic waits retain an awaited
nominal payload verifier and reject same-header wrong-type materialization after
process replacement. Public persisted DTOs gain optional members; existing
constructors remain. Positive retry backoff records exact old-resume consumption
before parking; ordinary pre-consumer Delay retains the envelope.

**Upgrade boundary:** legacy dynamic active/pending waits have no trustworthy
awaited payload proof. Drain them using the compatible previous build or qualify
a separate migration before upgrading. Missing original fields retain deterministic
null-cause/match-time fallback. This is not a mixed-version/rolling, CLR/assembly
rename materialization, native or released-version qualification.

The inherited ephemeral E04/E06 changes also include user-visible runtime/API
conformance: exact resource-grant ownership, resumed-event retention and nullable
CausationEventId, timer rollback/manual dispatch cancellation, and structural
wait timeout inside Parallel/ForEach joining as the child's outcome under the
existing contract. They are not merely verification additions. Actual local,
hosted and owner/external review status remains with the corresponding evidence
and supplied-review follow-up; same-session technical agents are labeled as such.

## Unreleased — addressed DAG wakes

A pending DAG observer keeps its first deliverable notice until its subscription
cursor catches up. On delivery the host reads the latest committed run state.
Use a fresh PostgreSQL schema or SQL Server provider schema for this prerelease.
Both providers changed their first-create migration, and an existing migration
journal from the preceding format will fail its digest check.

## Unreleased — DAG package verification

The candidate-package check runs a public DAG using five direct package references
and the in-memory provider. It reopens a run, verifies that a dependent node returns
`42`, and observes a child's cancellation from a second run handle. Full DAG
progression and SQL certification remain with the DAG track.
[Consumer](../tests/OrcaCore.DeveloperSurface.Guards/PackageFixtures/DagHosting/Program.cs) · [Package check](../eng/Test-Packages.ps1)

## Unreleased — SQL Server support

PostgreSQL is the v1 production storage target. The SQL Server package stays available as an experimental provider with real-database correctness certification and no qualified scale envelope.

This source build replaces the shared workflow document with immutable workflow facts,
stream heads and indexed records. DAG storage uses separate relational tables.
Resource pools and governance each retain a shared document.

This format requires a fresh target. The [offline conversion guide](../openspec/changes/isolate-workflow-storage-contention/artifacts/cutover.md)
covers verified `045b4caa` stores, writer exclusion, checked backup and restore,
and recovery after an uncertain switch. Do not mix writers or upgrade the journal
in place. Leave any unsupported source intact.

## Unreleased — durable resource governance

Custom durable providers must implement `IDurableResourceGovernanceStore.LoadLatestAsync`.
Read the partition version and its latest full-state record from the same committed
snapshot. Return version zero and a null record for an empty partition. For a
positive version, the record sequence must equal that version. The existing
`LoadAsync` operation remains available for full-history inspection.

The runtime uses the latest v1 record for startup, management reads and mutation
retries. A damaged current record stops recovery. Use the full-history read to
check earlier record sequences and checksums. Experimental SQL Server still
transfers the whole governance document on a read and rewrites it on a mutation.

## Unreleased — shared workflow value codec

Durable inputs, ephemeral detached state and DAG inputs now use the same
`orcacore-json-v1` check. Reconstructing a value with its declared type must
produce the same JSON bytes when encoded again. For example, if a private setter
causes `{"Value":17}` to decode as zero, the codec rejects a new submission
before binding its start key. A writable member or a matching constructor can
preserve 17.

**Durable initialization.** After a durable start binds its key, an `Init`
callback that throws or returns state the codec cannot round-trip now leaves
the instance `Failed`. Retrying with the same key and input returns that instance
with its recorded failure, including from another host. If the workflow deadline
expires before initialization finishes, the instance becomes `TimedOut`.

Both outcomes can occur before the first state checkpoint. In that case,
`GetStateAsync<TState>()` with the declared state type throws
`WorkflowStateUnavailableException` (`WF-STATE-UNAVAILABLE`), which carries the
instance ID. A missing instance instead throws `WorkflowInstanceNotFoundException`.
Earlier builds could run `Init` after the deadline and store its
result, including a default value, in the timeout checkpoint. Use
`GetSnapshotAsync()` to read the terminal status and diagnostic.

**Existing durable stores.** A typed state or output query can fail when stored
bytes cannot round-trip. The query leaves the stored record intact. A running
workflow whose continuation repeatedly fails to load an incompatible value can
park with a poison diagnostic. Re-arming retries the same bytes. A well-formed
DAG run input that its installed definition cannot reconstruct makes the run
unavailable on that host.

If an earlier write already stored zero or omitted the business value, even a
successful read cannot recover the original 17. Recovery needs the original
input or another authoritative copy. For greenfield development, use a fresh
store with matched binaries and recreate affected runs from that source. This
change provides no automatic migration for older instances.

## Published 0.1.0-preview.3

OrcaCore `0.1.0-preview.3` for .NET 10. This prerelease adds bounded Native AOT
and trimming support for the ephemeral engine from
[issue #13](https://github.com/dekrevedko/Workflow-orca/issues/13) and
[PR #14](https://github.com/dekrevedko/Workflow-orca/pull/14).
APIs, provider schemas and persistence formats may change.

## Ephemeral Native AOT and trimming

- The selected public-package closure is `OrcaCore`, `OrcaCore.Core` and
  `OrcaCore.Engine.Ephemeral`. The qualified profiles are self-contained JIT,
  fully trimmed JIT and Native AOT on Windows Server 2025 / win-x64 and
  Ubuntu 24.04 / linux-x64. This does not qualify other engines, platforms,
  runtime identifiers or every API in the twelve-package distribution.
- Register application source-generated JSON contexts using
  `WorkflowJsonMetadata.Register<TContext>()` before authoring/registering a
  definition or starting engine work. Use Metadata or Default generation,
  the fixed-codec contract's supported declared shapes and strong-value converter
  catalogue. Install the ephemeral engine before definition registration in
  trimmed/AOT applications. The registry is process-wide and seals at first use.
- Trimmed and AOT consumers use disabled JSON reflection without enabling a
  runtime switch, blanket warning suppression, private rooting or serializer hooks.
  Typed dispatch replaces selected reflective/dynamic paths. Missing metadata
  reports `SFE-TYPE-003`; unsupported declared shapes report `SFE-TYPE-002`.
- Write-only admission and included-member validation match the fixed codec,
  preserving exact serialized bytes, fingerprints and getter counts. The explicit
  .NET 10 generated omittable-member initializer restriction still applies.
- [Native source qualification run 40762764617](https://github.com/dekrevedko/Workflow-orca/actions/runs/40762764617)
  passed 384 cases across six native cells with one exact candidate feed. This is
  source evidence, not proof that a later release package passed publication.
  Normal publication now also gates the exact release CI package feed on those
  six cells before uploading release assets or publishing either registry.
- Live event delivery/resumption and outgoing publishing receive no native credit.
  The [support guide](https://github.com/dekrevedko/Workflow-orca/blob/master/docs/ephemeral-native-support.md)
  documents startup order, metadata restrictions, qualification evidence and limits.
  Preview.2 retains its historical unsupported trimmed/AOT result.

## Packages and installation

The release assets contain all twelve `.nupkg` files and `SHA256SUMS`. After
publication succeeds, install `OrcaCore.Engine.Ephemeral` at `0.1.0-preview.3`
from NuGet.org or the authenticated GitHub Packages NuGet feed. Use the same
version throughout the selected closure. GitHub release downloads can also form
a directory feed; a release URL itself is not a NuGet feed. See
[installation instructions](https://github.com/dekrevedko/Workflow-orca/blob/master/docs/packages.md).

The same verified package files go to NuGet.org and GitHub Packages. Fresh-cache
registry consumers verify restore origin, source metadata and execution after
publication. Retention and cooperative shutdown from preview.2 are retained.
Durable DAG execution remains incomplete; this is not a stable release.
