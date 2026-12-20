# Release defect review, 19 December 2026

This is a source review and integration test map. It supplements the
[18 December triage](issue-review.md). The twelve-hour results for `04d0f3fb`
predate these changes. Each test class below is part of the active
[application integration suite](../../../../tests/OrcaCore.Integration.Tests/CurrentSurface).

## Why these defects escaped

Three recurring design choices explain several reports each.

1. **The decision and its evidence had different scopes.** A stream version
   protects one instance. Two invoices with the same correlation can both
   read an empty subscription set and append successfully to different
   streams. The shared route must participate in the same commit. A similar
   mismatch let process-local dictionaries stand in for worker ownership.
   The regression needs a second writer and an observation between read and
   commit. Restart alone would miss this race.
2. **One flag represented multiple points in time.** Retry eligibility,
   physical step entry, deadline expiry and proof of physical return are
   distinct facts. A timed-out body can still be writing. The tests keep
   that body alive, attempt competing work and then let it return. They
   check both the visible outcome and the capacity that remains unavailable.
   A successful timeout assertion by itself would miss double admission.
3. **A convenient representation lost required information.** A set of
   schemas loses roles, a summary loses nested failure locations and a JSON
   round trip can omit the same field twice. Compare distinct inputs, query
   through independent APIs and reopen persisted results. A successful
   round trip alone cannot establish that different values stay distinct.

These boundaries also limit what the tests prove. The two-host cancellation
test uses separate service providers and PostgreSQL sessions in one process.
The package worker-loss drill exercises process death. A clean run of either
cannot explain the earlier [handoff timeout](handoff.json). Keep the two-host
invoice drain and the worker-loss drill as separate checks.

## Which component owns each decision?

| Reports | Design gap and repair | Integration evidence |
| --- | --- | --- |
| #80, #81 | A structural instruction cleared an event needed by the next business step. Publication and resource admission preserve the pending business resume. Acquisition consumes its own wake. Publication retires the event immediately only when the remaining straight-line plan proves there is no business consumer. Business entry or a consuming transition owns consumption. | `PaymentDeliveryTests` covers immediate and queued grants, causation, restart, redelivery and resource cleanup. |
| #82 | A schema set loses type roles. Both registries now check the exact handle type and root state on registration and lookup. References retain the state type internally. Existing persisted fingerprints are unchanged. | `DefinitionContractTests` swaps input and state roles independently on both engines and exercises the original handle. |
| #83 | Schema collection had separate traversals for fixed branches and dynamic items. The compiler now walks both recursively using the same nested instructions as lowering. | `ItemPublicationTests` checks dispatch from plain, conditional and leased bodies and the location of a rejected serializer. |
| #84 | A per-instance stream version cannot serialize a subscription shared across instances. Capture the route revision before checking the projection. The append compares both revisions. A racing writer forces a reload. | `WaitOwnershipTests` races eight invoices on both stores. `DurableResumeMetadataTests` deterministically inserts a competitor after an empty ownership read. |
| #85 | A committed start outlived a thrown registration error. Commit the failure at the observed position before returning ambiguity. A stale observation must reload. A rejected sibling set cannot leave one branch parked. | `WaitOwnershipTests` delivers a second payment before key replay, then checks the failed owner and pending inbox. |
| #86 | PostgreSQL B-tree keys included arbitrary text and expanded routes. The initial schema retains the text, uses hash exclusion constraints with full equality, and references the numeric root acceptance sequence from fanout targets. | `PostgreSqlOwnershipTests` uses high-entropy keys sharing long prefixes. Provider certification rejects the earlier journal digest and verifies that the pending route survives unchanged. |
| #87 | A process-local initialization gate cannot serialize DDL from other workers. Every schema owner takes the same transaction-scoped PostgreSQL lock. The journal and migration changes publish together. | `PostgreSqlOwnershipTests` boots three workers twice. Native initialization tests require both blocked workers to become ready and reject journal drift. |
| #89 | Waiting for a start-key lock could invalidate the earlier event lookup. Recheck the event under that lock before classifying the binding. | `PostgreSqlOwnershipTests` races eight pairs, replays both envelopes and exercises an incompatible start with a distinct event. |
| #91 | A human-readable summary cannot represent ordered causes, item indices or arbitrary code punctuation. Read the matching version of the failed root checkpoint through the existing failure mapper. Retain summary fallback for older or pre-checkpoint failures. | `FailureBoundaryTests` verifies snapshot, output query and output exception before and after reopening. |
| #92, #95, #111 | Root and item execution disagreed on business exceptions and cancellation. Classify at the author call, preserve domain codes, and keep engine cancellation separate. Replace invalid diagnostic characters before durable failure serialization. | `FailureBoundaryTests` covers returned and thrown errors, unexpected I/O, locally cancelled operations, blank messages, NUL and malformed UTF-16. |
| #101, #102 | Rollover preserved the deadline field while replay deleted its timer. Timer state now distinguishes instance and generation lifetime. A matched root resume is consumed atomically with replacement. Live descendants and leases still prevent rollover. | `GenerationBoundaryTests` checks idle expiry after replacement, repeated direct approval, and delayed rollover. |
| #120 | Snapshot membership and active subscription ownership are separate. An already targeted copy is consumed in the registration append without parking. EV-011 still prohibits two parked owners of the same key. | `WaitOwnershipTests` inserts a newer exclusive subscriber before two earlier recipients reach the wait, then checks replay and a separate correlation delivery. |
| #88, #93, #97, #99, #100, #103 | The start facade serialized unrelated work, yet a concurrent driver could reenter a single attempt. Separate per-instance admission from the step throttle. Recheck stream position at physical entry and elect a timeout independently of a synchronous prefix. | `DurableDispatchTests` covers key replay, unrelated starts, throttle contention, duplicate entry and synchronous stalls. |
| #90 | An in-process step dictionary cannot establish that a remote worker has stopped. The PostgreSQL provider holds an instance advisory lock on a worker session. The active worker watches committed request status and signals the specific attempt. Cancellation finalization waits for the owner to return or the session to disappear. | `RemoteCancellationTests` checks two independent service providers and a local control with real transactions, then simulates loss of the lock session. |
| #94, #118 | A deadline queued behind a running body cannot interrupt it. Both engines apply the earlier workflow or attempt deadline to the active body. The ephemeral interpreter also checks the workflow deadline between instructions. | `DeadlineDispatchTests` checks cooperative cancellation, chains, loops, item entry, repeated hosts and terminal state after physical return. |
| #96, #117 | A sleeping retry previously consumed its attempt timeout before admission. Persist eligibility separately from the attempt deadline, and give freshly admitted timed work a dispatch turn. | `DurableDispatchTests` records retry times and item order. |
| #98 | Only a pending leased retry needs the previous body to stop before another attempt. Fence an exhausted timeout immediately and retain ambiguous capacity. An empty throttle owns no transferable slot. | `DeadlineDispatchTests` blocks a leased body past the timeout, checks the next invoice cannot enter, then verifies the late result is fenced. |
| #104, #107, #108 | A worker missing a version cannot declare that a different version is invalid. A parked diagnostic belongs to operations, and a timed-out wait retains its authored location. | `ColdRecoveryTests` exercises version handoff, operational projection reads and reopened wait failures. |
| #105 | Terminal cleanup lacked evidence to distinguish structural waits from potentially active protected work. On cancellation, match the exact compiled plan, lease, blocked fiber, wait and successor. Release only a held wait scope that cannot contain a step. | `LeaseCancellationTests` reopens the owner on PostgreSQL and reuses the single slot. |
| #106, #109, #110 | The interpreter let application exceptions escape into infrastructure retry. Classify rejected dynamic pools and selector exceptions at their instruction, using the item reducer for independent outcomes. | `StructuralFailureTests` exercises conditions before and after suspension, output and item projections, item limits and a three-item settlement. The rollback tests inject a clock fault to retain precommit recovery coverage. |
| #112, #119 | Long logical deadlines exceeded the platform timer range. A single dispatcher also let one suspended workflow block another. Cap each wake while retaining the absolute deadline and coalesce automatic dispatch per instance. | `DeadlineDispatchTests` arms 90-day timers and blocks a sibling. `EphemeralTimerTests` advances a controlled clock through the intermediate wake. |
| #113, #115, #116 | The worker claimed a batch but only the current record had cleanup. The batch owner now releases unfinished work. Outbox release checks the dispatch attempt. The timer worker limits cleanup to the outstanding suffix during its claim lease. | `BatchDrainTests` checks claimed rows at shutdown and all twelve outputs on a replacement PostgreSQL worker for each lane. |
| #114 | Re-encoding cannot detect fields omitted both times. Reject unannotated public fields during JIT shape discovery and reject value tuples in generated contracts. Validate inbound wait shapes without adding their schema to persisted fingerprints. | `FieldContractTests` covers input, state, events, items, branch results, output, and distinct start facts with an included field. |

## Findings from the broader provider suites

The combined revision `b209159f` passed the issue-specific suite. Existing
provider tests then exposed interactions between the changes. Its hosted
package job was cancelled during testing. It is excluded from promotion.

- An authored payment and a pool notification can reach the same fiber.
  Bind the notification to the lease wait ID, consume it in the acquisition
  command and leave the authored resume available to the posting step.
  Conversely, a publication followed only by a delay and termination can
  retire the resume in the publication commit. The two checkpoint interleavings
  in AC-323 still require a single external outbox record.
- Inspecting a candidate lease while already owning the local execution slot
  prevented the competing owner from entering. Inspect first, acquire the
  execution slot, then claim and revalidate. The collision test advances the wall clock
  to the deadline before delivering the original timer. This isolates the
  competing drive without blocking a transaction.
- A retry timer proves eligibility. It cannot prove that an earlier worker
  returned. Keep an acknowledgment for delayed protected retries, check it
  before admission and retain ambiguity after a host change. A provider error
  during entry validation must surface even when the deadline wins. The
  physical task must be joined before an operator can attest to its return.
- AC-626 pins the legacy root failure slice. Preserve its byte representation
  and the normalized business code in the same commit. Only a matching
  committed summary and root checkpoint expose the normalized root code.
  Structured items carry the normalized code before the outcome reducer runs.

## Compatibility and release checks

- The PostgreSQL worker uses one additional private, non-pooled connection for
  session locks. It polls committed cancellation status every 100 ms while
  steps are active. Deploy workers together. Older workers cannot participate in
  this coordination. A lost connection can fence an attempt, but cannot prove
  that external work stopped. Use idempotent side effects and honor the issued
  token before committing application transactions.
- Timer release still identifies a claim by timer ID. There is no provider
  attempt token at this boundary. Cleanup stops at the original lease deadline.
- Use properties or explicitly included fields in contracts. In
  [run 50494931698](https://github.com/dekrevedko/Workflow-orca/actions/runs/50494931698)
  all 56 cases in each trimmed consumer passed, but three new IL2026
  diagnostics per OS correctly blocked the archive. A trimmed JIT can
  generate dynamic code without retaining field metadata. Field discovery
  now requires both dynamic code and JSON reflection. The diagnostic
  allowlist is unchanged. With reflection off, generated metadata cannot
  discover arbitrary omitted fields. Avoid unannotated public fields in
  these payloads. The value tuple check remains independent of reflection.
- The #82 guard prevents local reuse of incompatible type roles. A changed
  deployment must still increment the definition version. The older persisted
  schema set cannot attest which CLR type occupied every role.
- PostgreSQL requires a [fresh schema](../../../developers/durable.md#cut-over-to-the-new-postgresql-schema).
  The proposed automatic upgrade was rejected by the greenfield schema guard.
  Same-build restore and the previous deployment remain separate.
- Keep the original sources, failed trials and checksums. Qualify a single
  combined archive after the remaining fixes. Throughput, p95 and restore
  duration are advisory for 1.0. Restore, drain and correctness remain required.

## Follow-up on the combined packages

[Archive 6d444cb5](../correctness/README.md) exposed two more places where
one observation omitted facts needed for the decision.

- **#114 and inherited contracts.** A reflected list of properties and fields
  on the most derived type excludes private base members, even when the
  serializer includes them. Distinct members can also share one JSON name.
  On reflection-capable JIT hosts, inspect each declaring level and group
  true overrides by the base getter. Reject conflicting names before a
  start or event can consume them. Explicit aliases can keep both members.
  `NestedFieldContractTests` checks private members, ignored overrides,
  hidden members, aliases, event admission and start identity. The limits on
  inspection when reflection is disabled still apply.
- **#90 and connection lifetime.** A retained session can outlive the
  backend that provided it. If a reused session fails transiently while
  idle, retire it before one fresh lock attempt. At this point no step
  has entered. Any active owner makes this unsafe. Signal all affected
  owners and require new admission. `ActivitySessionRecoveryTests` checks
  unrelated starts and key replay. `PostgreSqlActivitySessionTests` checks
  both active owners, stale disposal and shutdown.

## Further reports and application scenarios

| Reports | Decision and regression |
| --- | --- |
| #122, #123 | Catch a failure at the individual timer or instance. Release its own claims and report the errors after other groups finish. A parallel loop's sibling cancellation token cannot represent a user cancellation. `PumpFaultIsolationTests` injects a rejected timer write and a failed continuation acknowledgement while other charges are active. |
| #124, #82 | Local registries can agree internally and still disagree with a second worker. PostgreSQL now binds a whole catalog to structural fingerprints, in key order, before exposing handles. `DefinitionOwnershipTests` races two writers, rolls back an earlier insert on conflict, resumes the original invoice and starts a new version. `DefinitionContractTests` checks state roles before staged deduplication on both engines. The local role check does not change the stored fingerprint format. |
| #125 | The step adapter knows the final attempt. Ingress knows the result returned to the caller. Record spans per attempt, count settling attempts once and count duplicate deliveries at the ingress boundary. Internal inbox consumption races are separate. `RuntimeSignalTests` checks listeners across both storage providers and ephemeral step execution. |
| #126 | Document 17 fixes the host options for v1. `HostedPolicyTests` measures the requests and peak concurrency on an actual worker. See [operator guidance](../../../developers/durable.md#size-a-worker-and-plan-shutdown) and the [proposed numbered edits](proposed-spec-reconciliation.patch). The reviewed contract text remains pinned pending review. |
| #116 | The application host and pump shared a 30-second deadline. A 50-second test host concealed the cleanup race. Start the drain at application shutdown or service stop and cancel remaining work at 25 seconds. `BatchDrainTests` now checks claim release and replacement under the default host budget. Cancellation must still be cooperative. |

### Independent scenarios

The [PR #121](https://github.com/dekrevedko/Workflow-orca/pull/121) tests and
samples were overlaid on a disposable source checkout. The branch itself
was unchanged. [Results](pr121.json) include opt-in contract tests. The
first run exposed the shutdown defect. After its repair, 117 of 119 executed
unmodified cases passed. The explicit worker-loss test ran separately and passed after the claim lease expired. Two incompatible expectations remain visible.

- #114 expects tuple fields to survive serialization. The v1 codec rejects
  that input before registration. A separate variant using a record with
  named properties returned the expected quantity of 13.
- #120 expects four simultaneous waits on the same correlation key.
  EV-011 rejects the second registration. A separate variant using four
  direct deliveries with distinct keys reached all four jobs. The existing
  buffered fanout regression remains separate.

The adapted cases establish the supported alternatives only. They do not
convert either original failure into a pass.

## Master design review

The last eight reports cover three places where separate operations need a
shared definition of completion. The test names below refer to the same
application integration suite as the earlier tables.

| Reports | Design decision and evidence |
| --- | --- |
| #127, #128 | A review mark changes both diagnostic views while the tickets stay held. A definite protected failure persists its cause before releasing the exact tickets. Only the matching receipt permits terminal publication. `LeaseFailureBoundaryTests` restarts a host between release and publication and checks that the step executes once. An ambiguous outcome still requires review. |
| #133 | A queued request can consume capacity later even if it holds no ticket yet. `LeaseCancellationTests` blocks the PostgreSQL queue update, checks that the workflow stays nonterminal, then verifies both pools and the durable `CancelledBeforeGrant` record before accepting the timeout. |
| #129 | Read the projection and its waits in a single PostgreSQL statement. If the checkpoint is newer, reload the view. `SnapshotConsistencyTests` races a payment match against that read and checks the entire wait including its version. |
| #130 | A failed transaction and a committed retry are separate observations. `DeadlockRecoveryTests` checks PostgreSQL deadlock detection, retry events and both transfer receipts. The independent sample branches retain their own test code. |
| #132, #134, #135 | A timer signal can precede its deadline, a synchronous callback can block before returning a task and a query can cancel independently of the engine. `EphemeralAttemptBoundaryTests` covers rearming after a clock change, publishing a logical timeout while work still owns capacity and retry after rollback. A timeout cannot forcibly stop arbitrary application code. |

### Release boundary

The [held archive](../correctness/README.md) predates these changes.
Its interrupted campaigns earn no endurance credit. Review the source and
integration results on master separately from release qualification. Before
release, rebuild from master, independently verify the package hashes and
repeat the full twelve-hour durable and ephemeral campaigns. Restore and
drain must succeed. Throughput, p95 latency and restore time are advisory.
