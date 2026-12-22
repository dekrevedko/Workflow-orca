# Proposed canonical amendments

Target `b3e98dbd` with the [pending grouping amendments](../../bound-durable-continuation-grouping/artifacts/contract.md). Reserve grouping's DU-087, DR-085–086, PR-084–085 and AC-682–686. Apply these changes after those insertions in the combined contract. Recheck identifiers and cross-references on any rebase. No canonical adoption, API activation or implementation is part of this packet.

Append the six blocks verbatim from the [surface](../specs/developer-facing-surface/spec.md), [runtime](../specs/durable-runtime/spec.md), [persistence](../specs/durable-persistence-and-outbox/spec.md) and [management](../specs/management-and-querying/spec.md) deltas under their existing canonical capabilities, omitting operation headers. Preserve current requirements. Apply the following numbered amendments in the same reviewed synchronization.

## Amend [17 §17.4](../../../../docs/specs/17-selected-mode-capability-matrix.md)

Insert the two members and sealed type from [Proposed declarations](configuration.md#proposed-declarations) exactly once. Retain the four grouping members on the worker options type. Import [Inclusive limits and effects](configuration.md#inclusive-limits-and-effects) and [Related settings](configuration.md#related-settings) as normative policy, replacing proposal links with the adopted grouping rules. In the namespace and package table include `DurableHostPolicyOptions` in the `DurableEngineHostOptions` row. The [authoring companion](../../../../docs/specs/17-public-authoring-contract.cs) contains no host declarations.

After the sentence ending “never silently defaulted or normalized” insert the following paragraph.

Omission of the initialized `OperatingPolicy` property SHALL supply its documented defaults. Explicit null remains invalid. Required structured and resource options remain required. Validate all declared values before any service collection mutation. Own a snapshot of all values and collections. Equivalent repeats including explicit defaults SHALL be idempotent. A different declared value, including a masked limit or `WorkflowEventFailureLimit`, SHALL reject the duplicate without altering the accepted profile. Existing set and keyed collection comparison rules continue to apply. The only zero allowance is grouping's supplemental record limit. No public hosted-service options type, binder or reload path is introduced.

## Append to [06](../../../../docs/specs/06-requirements-durable-execution.md)

### DU-088 Operating policy follows the worker

The worker SHALL use its frozen local operating policy for new decisions. Host replacement SHALL preserve current execution authority, committed obligations, prior dispositions, active leases, recorded eligibility times, failure counts and external workflow publication limits. A setting change SHALL NOT be a workflow version, a compatibility signal, a source of execution authority or an excuse to replay a completed effect. Apply DR-087–089 and PR-086–087.

## Amend [16](../../../../docs/specs/16-requirements-durable-driver.md)

In the paragraph before DR-036 replace the first two sentences beginning “DR-033–036, DR-051 and DR-060” with “Retain existing public host settings and add the typed operating policy in document 17 §17.4. Apply DR-051 and DR-087–089 within the independent safety bounds in document 11.”

Replace the opening paragraph of DR-051 through “Required budgets” with the following, keeping the list, grouping insertion and subsequent semantics.

The existing typed Durable worker registration SHALL expose worker concurrency, grouping limits, continuation interval, batch, lease, recovery cadence, stop, retry, segment, outbox, timer and operational settings under document 17 §17.4. Validate at registration and verify the internal projection before startup. The required budgets follow.

Replace DR-OQ-3's resolved paragraph with the following.

- **DR-OQ-3 (RESOLVED)** The normal defaults are 64 committed commands and a 30-second admission deadline. Apply DR-088 to overrides and shared work. This corrects the historic 256 reference and retains the shipped defaults. Warning thresholds cannot replace admission limits. Unbounded segments remain unsupported.

Replace the final sentence of DR-AC-031 with “Invalid public options SHALL fail registration before mutation. A conflicting internal projection SHALL fail startup before work. Valid overrides SHALL be demonstrated at running workers, claim requests, observed admissions, failure and stop decisions and operational observations under AC-687–692.”

Append the following requirements.

### DR-087 Discovery, service failure and drain

Hosted services SHALL use the documented intervals, bounds and leases in document 17 §17.4. Keep ordinary ticks, wakeups, refill, expired-owner scans and source rotation independent subject to worker availability. The hosted caller batch starts at `ContinuationPumpBatchSize` before any fair reduction. For ordinary reads use the smaller of B and the resulting allowance under DR-085. Owner discovery, promotion and inbox each use the base batch as a ceiling independently of B. The guarded cycle delay SHALL use `TransientFailureBackoff` with stop cancellation and existing reporting. Preserve per-record retry evidence.

On first service or application stop, close admission immediately. Cancel remaining entered work at `ContinuationDrainTimeout`. Limit cleanup to that deadline plus four seconds measured from the same origin. Preserve earlier outer limits, conditional claims, protected duties and crash recovery under DR-033. No extension per group, worker or record.

### DR-088 Segment admission and local fairness

Every worker entry and resumption SHALL derive its normal budget from `MaxCommandsPerSegment` and `MaxSegmentDuration`. For required shared work and follow-ups independently cap the projected command budget at 32 and duration at one second. Retain any smaller configured value. Additionally, each follow-up SHALL admit at most one command. Keep a maximum of three follow-ups, two dispatch opportunities and one immediate retry admission per visit without interrupting required settlement. Preserve DR-051 elapsed and command admission, document 11's separate decision limit and DR-083 visit bounds, yielding with a durable successor or recoverable attempt. Preserve control opportunities, existing protected duties and independent structured path limits. If the deadline expires before a first command can be admitted, report exhaustion without progress, preserve retryable work, avoid a tight retry loop and never quarantine for that reason. Progress requires an eligible visit with enough time for admission.

### DR-089 Consecutive continuation failures

For each attributable failed drive under DR-036, apply the handling worker's `ContinuationMaxDriveAttemptsBeforePark` to the resulting consecutive count n at the unresolved position. Count one grouped visit once. Quarantine at or above the threshold. Below threshold persist the delay `min(60 seconds, ContinuationInitialFailureBackoff × 2^(n − 1))` from the failure decision, with saturating arithmetic. Use authoritative provider time under exclusion per DR-015 for the durable failure decision and eligibility recheck at the current position on every entry path. A local clock SHALL NOT set the recorded date or authorize or indefinitely suppress a drive. Honor the existing due time and count before the next eligible attempt. Never quarantine merely because a new worker has a lower threshold. Preserve the DR-036 classification and reset rules, stale-write checks, workflow-level retries, inbox handoff policy, publication limits and prior quarantine.

## Append to [10](../../../../docs/specs/10-provider-model-and-extensibility.md)

### PR-086 Host operating policy is an additive registration contract

The Durable hosting package SHALL own the typed worker policy defined in document 17 §17.4. Existing valid registrations and callback-only ingress SHALL remain usable. Tighten rejection of conflicting duplicate registrations to include the event failure limit. Keep one frozen source per worker and validate its hosted projection before work. Publish XML remarks, ranges, cross-setting behavior, tuning and restart guidance and a compiling public example. No provider API extension, package dependency or schema migration is required.

### PR-087 Work claims preserve each lane's duration and batch

Use the outbox settings for lifecycle, workflow-event and hosted DAG child and ready requests, the continuation settings for ordinary continuation requests and the timer settings for fenced timer requests. PostgreSQL, SQL Server and InMemory SHALL preserve their authoritative clock, precision, selectors, capability checks, fencing and attempt-specific conditional settlement. Apply a new duration only to new claims. Abandoned attempts SHALL recover under their recorded expiry. Preserve direct requests, legacy overload defaults and all stricter worker and grouping limits. Never substitute a claim lease for resource review, execution authority, protected evidence, run turns or observer leases.

## Amend [11](../../../../docs/specs/11-non-functional-requirements.md)

In NF-031 after “are the sanctioned load-shaping tools” add “Durable pump worker, batch and record limits and bounded segment admission under DR-051 and DR-085–088 are also sanctioned operational controls. They do not change MG-060–065 resource ceilings or establish general host-wide advancement admission.”

In “Ownership timing and qualification” replace “expiry discovery every 5 s” with “independent expiry discovery scheduled every 5 s by default, configurable down to 1 ms in document 17 §17.4 subject to worker availability”. Replace “Preserve existing public options” with “Preserve existing public options and enforce the separate operating-policy bounds in document 17 §17.4. All other owner timing, control, decision, transaction and lock bounds remain independent.” No additional qualification claim.

## Amend [09](../../../../docs/specs/09-requirements-management-operations.md) and [15](../../../../docs/specs/15-requirements-observability-otel.md)

Append to MG-040 “Durable hosted inactivity observations SHALL follow MG-084.” Add the requirement below. In document 15 immediately after the instrument table containing `orca.instances.stuck`, add “Durable hosted inactivity observations follow MG-040 and MG-084. Include the applicable threshold in the corresponding stuck diagnostic without a new metric dimension.”

### MG-084 Hosted inactivity observations

Use `OperationalSweepInterval` for hosted operational observation and the associated scoped reservation maintenance sweep. Use `StuckDetectionThreshold` for hosted inactivity statistics and related diagnostics. An explicit statistics request SHALL retain its own threshold. Observation alone SHALL NOT authorize state changes. Preserve independent heartbeat, timeout, release, recovery and lifecycle requirements.

## Append to [12](../../../../docs/specs/12-acceptance-criteria.md)

- **AC-687** Compile public defaults and overrides. Verify bounds, immutable equality, conflicts, no partial registration, role isolation, startup, package ownership and XML.
- **AC-688** Verify independent scheduling, competing sources, smaller caller bounds, failure backoff, stop, drain, cleanup and preserved recovery with a controlled clock.
- **AC-689** Verify actual inline, resumed, shared and single-command follow-up limits. Verify exhaustion before first admission, safe paced retry and progress once admission fits. Cover cooperative overrun, cancellation and protected obligations.
- **AC-690** Verify provider-authoritative failure dates and due checks with opposite host clock skew, retained signals and recovered visits, durable failure counts, cap, replacement with conflicting settings, grouped outcomes, poison, resets and independent retry domains.
- **AC-691** Verify every claim lane, provider time and precision, loss, replacement, stale settlement, defaults and mixed hosts on all three providers at their supported tiers.
- **AC-692** Verify periodic observations, maintenance cadence, explicit query override, threshold diagnostics and absence of threshold-driven state changes.

## Extend the [source map](../../../../docs/normative-source-map.md)

| Proposed requirement | Capability | Numbered sources | Acceptance |
|---|---|---|---|
| Durable worker registration freezes one complete operating policy | developer-facing-surface | PR-086, 17 §17.4 | AC-687 |
| Durable hosts schedule discovery and stop from the frozen policy | durable-runtime | DU-088, DR-051, DR-087, 11 | AC-688 |
| Durable segment admission uses the configured worker budget | durable-runtime | DR-051, DR-088, 11 | AC-689 |
| Continuation policy changes preserve durable failure history | durable-runtime | DU-088, DR-036, DR-089 | AC-690 |
| Hosted work claims carry lane-specific limits through every provider | durable-persistence-and-outbox | DU-088, PR-087 | AC-691 |
| Durable operational sweeps use a host-owned inactivity threshold | management-and-querying | MG-040, MG-084, 15 | AC-692 |

Capture transition of exactly the authorized rows in the [pending inventory](pending-openspec-provenance-2026-12-21.md). Preserve predecessor evidence. Require independent synchronization review and a reviewed checkpoint before API fixture or runtime edits.
