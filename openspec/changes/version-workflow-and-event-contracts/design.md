## Context

Execution-owner base `15b42f9e` already serializes authoritative mutations. PostgreSqlDefinitionCatalog compares only the structural fingerprint. DefinitionCompiler sorts type identities and intentionally excludes inbound-only payloads. A host can accept another root type from the same inventory and read saved 2500 as a string. An owner grant cannot prove data compatibility. This is the prerequisite for the two later changes.

## Goals / Non-Goals

Make one version mean the same data and roles across hosts, both engines, cold restart, generated metadata and typed reads. Keep application behavior and delegates in the worker. No new registry daemon, general schema compatibility language, executable plan storage, type scanning or autonomous upgrades.

## Decisions

### One immutable manifest per definition

The compiler emits a readable record and its digest. A structural fingerprint alone misses role swaps. Keep plan, mode, compiler/envelope compatibility and fixed codec checks distinct. In each deployment catalog (one durable store incarnation or one Ephemeral registry), key workflows by exact ID/version and concrete events by ordinal name/positive event version. Do not partition event bindings by workflow version or worker. Each store is a single application trust domain. Isolate unrelated applications in separate stores. In the workflow manifest bind the nominal type of each role, including family target and member reader, by the versioned nominal proof of DR-063. This catches swaps of distinct same-shaped DTOs. Require a new workflow version for nominal changes even if a compatible CLR rename leaves wire identity unchanged. Keep these proofs out of event wire identity. Local CLR assignability and exact handle checks remain additional checks.

| Manifest section | Recorded facts |
|---|---|
| Header | Manifest format, fixed codec ID, mode and role scheme. Bind plan fingerprint separately. |
| Values | Root input, state and output or explicit no-output marker. Each branch state/result, item, item state, result and persisted projection value binding by authored path and role. State schema revision is its content digest. |
| Events | Every static wait and publish by path and direction, signal-only wait, no-payload publication or concrete wire shape and version. Include nested and item-only uses. Two runtime types with identical JSON in different roles still need independent local type checks. |
| Extensions | Empty subscription set initially. The typed subscription change adds ordered declarations and sorted concrete bindings. Reject unknown formats. A dynamic wait captures its selected event binding separately at registration. |

Use fixed codec metadata, with identical validation in generated and reflection paths. Reuse the DAG shape walk principles, excluding assembly names from event identity. Produce deterministic UTF-8 JSON using fixed field order, no whitespace, invariant integers, explicit null/absent markers, ordinal order for maps and sets, fixed escaped UTF-16 code units for strings and authored order for arrays. Hash canonical bytes with SHA-256 and compare canonical bytes on equal digest at admission. Include primitive kind/width, nullable presence, ordered encoded fields/properties, requiredness, nested shapes, collection and map representation, enum values, approved discriminator mappings and product converter format. Reject ambiguous names, unapproved subtypes, cycles, omitted data and missing metadata before mutation. Compare emitted member order because the codec checks exact read/write byte equality. Values and examples never enter schema data. Semantically different meanings with identical bytes still require an authored version bump.

### Atomic admission and stable reads

Compile and validate locally before publishing a catalog snapshot. Mode and host compatibility checks retain priority. Compare all staged duplicate keys, including input/state/output and descriptor types, before installing any handle. In one provider transaction compare or create all event and workflow rows in canonical key order. Direct, staged, DAG, first lookup and lazy activation use this same operation. A conflict rolls back every new binding and leaves the existing registration callable. Report the existing typed registration conflict with both plan identities, identify the first differing role/path and schema digests in diagnostics, even when plan fingerprints agree. Do not reveal values. Missing catalog support is an incompatible provider at startup. Test two concurrent first writers, including one aborted transaction and a lost successful response.

Use immutable references in the start binding, started fact, checkpoints, typed outputs, outbox and DAG child references. Verify store incarnation and exact digest before typed lookup, input decode, author admission, cold position, state/output read or rollover. This includes completed instances and projections reopened through another host. Verify references against the trusted registry and pinned event facts even if two plans have equal fingerprints. Cache verification only for one immutable binding, boot and store incarnation. Restore invalidates caches. The fixed codec still checks actual value round trips. Missing local code defers execution. An integrity mismatch stops decode and produces an observable diagnostic. Never silently rebind.

### Event schema before payload use

Only trusted registrations can create event schemas. Explicit AddOrcaCoreEventReader and AddOrcaCoreEventWriter declarations in document 17 stage local adapter capabilities separately from the typed workflow declarations. Install them before accepting calls, including callback-only ingress. Use closed generated codec metadata when selected. An untyped wait is signal-only and makes no producer schema claim. It may observe a typed event without materializing it. A payloadless producer or explicit payloadless transport mapping instead binds the no-payload schema and conflicts with a typed one. Preserve both cases of TypedBytesOnPayloadlessWait by explicitly staging a typed reader. Missing or malformed dynamic proof cannot gain typed access. Callback-only hosts may accept known wire contracts without a workflow executor. Resolve declarations against catalog metadata before a new durable acceptance. Unknown or incompatible wire schemas cannot establish ownership. A trusted callback adapter may install an explicitly configured event declaration first through the same catalog comparison. Keep EV-012 outcomes closed. Include concrete wire schema digest (or explicit absence) and StartOrDeliver input schema digest in the normalized envelope, include input schema in pending and started key comparisons. Equal bytes for int and long are distinct. Compare an accepted ID before route or compatibility rejection. Reject a new unsupported mapping with NotSupportedException, invalid value with fixed-codec validation and no ownership. No CLR or host name enters this comparison. Missing local transport readers defer to a capable adapter upstream. Invalid new values fail validation before acknowledgement. StartOrDeliver stores the declared input schema and bytes with the intent even when the workflow registration has not arrived. An exact executor compares them before creating a workflow. Never infer a workflow binding from an incoming message.

Dynamic waits bind a known descriptor or atomically register the trusted in-process selection with its wait. Reject disagreement before parking or consuming. Keep per-wait nominal proof for dynamic/cold reads in addition to wire shape. Do not discover a local type from an envelope or stored type string. Explicitly map concrete readers using the trusted catalog. Unchanged wire identity across CLR rename does not by itself authorize opening a previously pinned nominal wait.

## Risks / Trade-offs

Exact equality can reject a compatible change. A new authored version makes that choice explicit. Schema growth is bounded by definition limits and storage admission before acceptance. Preserve old readers for retained typed results. Generated metadata must include all approved reachable types and use no unbounded reflection. SQL Server remains experimental.

## Migration Plan

Ship the catalog, worker and subscription format changes in one coordinated pre-release storage cutover if deployed together. Drain old work, retain access to required historical results, fence old writers and provision a fresh versioned store. No in-place guessing or silent digest backfill. Rehearse restore with a new incarnation. Roll back before new acceptance by fencing the new store and restoring the prior deployment. After acceptance retain compatible readers and roll forward or perform a separately verified migration. Ephemeral redeploys after process-local drain.

## Open Questions

No unresolved semantic choice. Benchmark bytes and registration time with a large generated catalog before setting operational defaults.
