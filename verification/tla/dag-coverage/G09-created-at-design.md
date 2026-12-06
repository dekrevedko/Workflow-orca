# G09 — raw projection creation-time recovery

Status: design/test gate pending exact Astra 6.2 review. No product fix applied.
Branch: `codex/dag-tla-coverage`, entry `9691419963f7ad0f6d6e7eb85142c0611b95f836`.
Freshly fetched master `7d125ce08afab7d19eaa87e443f57a7fd08a092e` is integrated.
This follows G00–G08; their frozen records and final PR62 attestation keep their
original source identities. Reviews here are commissioned same-session technical
reviews. Preserve the unrelated primary X: checkout and other worktrees.

## Reproduction and authority

DU-011/012 and document 06 §§6.1–6.2 make committed facts authoritative, checkpoints
materializations at version W, and projections derived. DU-042 retains instance
identity through continue-as-new. The public G06 StartedAt repair remains intact.

Two fresh native InMemory processes at the clean entry source reproduce the raw
defect through the actual provider ports, aggregate loader and commit materializer:
start/original raw CreatedAt/full journal replay are 00:00 UTC; an empty-suffix
checkpoint reload has null dates; cancellation at 03:00 materializes and stores
CreatedAt 03:00. UpdatedAt correctly becomes 03:00. The outgoing projection is
already wrong, excluding provider rewriting or a lifecycle-origin reset as causes.
Raw diagnostic source/launch/output and complete 4,576-path source index are under
`.codex-run/created-at-followup/`; these are not credited as xUnit test rows.

The checkpoint mapper supplies null dates and BeginReplay fills CreatedAt from
the first observed later event. Fix aggregate recovery rather than preserving
possibly wrong projection values in provider upserts. Shared BeginReplay behavior
remains unchanged, including resource-only/unstarted bookkeeping streams.

## Persisted metadata and recovery

Add exactly two nullable public init properties to the existing
`WorkflowRuntimeCheckpointState`: `DateTimeOffset? CreatedAt` and `UpdatedAt`.
They carry the aggregate dates at that checkpoint's stream version. Use
JsonIgnore(WhenWritingNull) so absent legacy metadata retains its existing JSON
shape. Constructors and existing fields remain; no DDL, new envelope version,
new business semantic requirement or provider-port method is introduced. This is
an additive provider DTO/API and wire change and must receive explicit review,
an exact API baseline update and actual provider serialization qualification.

Persist both dates in ordinary checkpoint creation and both plain/structured
continue-as-new paths. For plain continue-as-new, capture dates after projecting
the continued event: retain original creation, use that event's update time and
clear only the generation's existing runtime obligations. InMemory and SQL Server
field-by-field runtime-state clones must retain both values. PostgreSQL's existing
source-generated JSON runtime_state storage must round-trip them. No read-side
metadata write is introduced.

Load the checkpoint and its ordered suffix exactly as today. For W > 0:

- A complete date pair is trusted as committed checkpoint state, under the same
  intact-selected-writer assumption as existing checkpoint metadata. Map it before
  suffix replay. Modern loading must perform no genesis/history lookup.
- If either date is absent/null, load history through the existing port and inspect
  only the captured prefix `[0, W)`, after checking that it exists and W is safely
  representable as an index. Never adopt its later head, events or version. Every
  prefix fact must belong to the requested/checkpoint instance.
- A prefix starting with WorkflowStarted must have exactly one start in the prefix,
  with each available checkpoint definition ID/version component matching it.
  Recover creation from the first start and update from fact W, then replay only
  the originally captured suffix. Neither projection data nor the wall clock is
  a date oracle. UpdatedAt is the last event in order, not max(timestamp).
- A known definition component requires such a bound first start. If both header
  identity components are absent and the prefix contains no start at all, preserve
  supported unbound bookkeeping semantics: derive both dates from first/Wth facts,
  without inventing workflow identity or claiming a started workflow. A later start
  inside that prefix is malformed rather than a bookkeeping exemption.
- For partial pairs, deliberately reconstruct **both** from the prefix, replacing
  even a contradictory supplied partial value. Never mix a hint with recovered
  history. A complete forged pair is not independently authenticated by this fix.

Require requested/checkpoint instance agreement. At W = 0 with no dates, retain
the ordinary empty/suffix path and no prefix lookup; a real first start in that
suffix supplies the origin. A non-null date at W = 0 is impossible attributed
metadata and fails visibly. No-checkpoint empty/nonempty behavior is preserved.
Do not impose UpdatedAt >= CreatedAt: recorded clocks can move backwards.
Missing/short/ambiguous/wrong-identity history and provider I/O/cancellation must
propagate before any append; a subsequent independent load can retry normally.

Keep optimistic version/fence selection and execution-position reload unchanged.
The next winning projection-writing commit self-heals an already drifted legacy
summary. A read-only query does not mutate storage; old terminal summaries without
another write are not silently migrated. No bulk data migration, implicit repair
API or process-wide identity cache is part of this engine conformance fix.
Legacy fallback assumes the retained committed prefix through W, which the three
current providers retain until whole-instance purge. It costs a full-history read
only for legacy/partial checkpoints until a new checkpoint carries the pair.
An old writer may drop the pair again; such a record takes the same legacy path.

## Executable test gate

Use compiled new tests; the old AggregateLoader/CheckpointMapper test classes are
compile-excluded and receive no credit. Use real provider registration/ports and
normal command/materialization boundaries. Independently read committed start
and raw `IWorkflowProjectionStore.GetAsync`, before any public GetSnapshot call.

1. Cold root start -> real parked checkpoint -> resume/completion, and independent
   cancellation/termination schedules, across InMemory/PostgreSQL/SQL Server.
   Distinct whole-second UTC T0/T1/T2 are PostgreSQL-representable. Assert origin,
   advanced activity/status/version, expected journal and original identities.
2. Modern empty/nonempty suffix: dates survive provider cloning, loader and next
   materialization; exactly checkpoint + selected suffix reads, no full history.
3. Legacy omitted/null/partial metadata, including contradictory partial and an
   already-wrong summary: recover both authoritative dates, then self-heal only
   on a real winning commit. No-op/read-only operations emit no repair writes.
4. First/Wth ordered dates with a backwards clock; both continue-as-new variants
   preserve original creation and use the new fact's update time.
5. Empty/no-instance, zero-version absent/impossible metadata, optional identity
   components and supported unbound resource/bookkeeping checkpoints.
6. Corrupt legacy prefix (missing, short, duplicate/non-first start, wrong instance,
   definition/version); provider failure/cancellation; no append or partial repair.
7. Race after captured suffix: later history cannot advance the selected aggregate;
   a stale CAS loses with no summary mutation. Do not substitute a synthetic error
   for the actual native version-conflict boundary.
8. Exact public API budget; old absent JSON/old-reader dropping fields; full 100ns
   ticks and non-UTC offsets in metadata round trips, separately from PostgreSQL's
   raw projection precision. Retain the G06 stale-projection StartedAt regressions.

Use existing provider round-trip fixtures where sufficient. Challenge new oracles
with narrow source controls (omit persisted dates/clone, use latest history or a
new suffix origin), require the intended failed assertion and restored passing
flanks, and retain exact source/compiled selection/native exits. Timeouts and
empty/skipped/compile-error rows provide no qualification.

## Sequence and completion

1. Review this exact design/API/wire/test gate with Astra 6.2, then commit the gate.
2. Add meaningful compiled regressions, record their intended reds, implement the
   minimal repair, and obtain implementation review before coherent checkpoint.
3. Refresh only live inventories, source/package pins, API baseline, declaration
   accounting and prerelease successor as necessary. Preserve historical receipts;
   review exact current closure and test identities, including G07 registry changes.
4. Run the focused native/compatibility/controls and affected suites, obtain actual
   evidence review and commit. Fetch master before reviews/commits and at least
   every thirty minutes; integrate parallel changes at coherent checkpoints.
5. Push the same branch/PR62; require the new final head's applicable hosted matrix,
   inspect actual artifacts with Astra and retain a new read-only attestation
   outside its own source commit. Existing 96914199 qualification is historical
   for this follow-up. No merge/release authorization is inferred.
