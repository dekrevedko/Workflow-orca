# R07 — management and current-state recovery

Design candidate for Astra6.2 review; tests-only baseline comes first. Entry
2099f7e0015f197b9c5f9281cef8f41c96b28125; master9131aacc integrated. R06 is locally
qualified at e5a2d3c1, with its own immutable evidence. No new native R07 passing
credit or production repair is established by this inventory.

## Authority and explicit read semantics

Canonical owners: durable-runtime's lexical occurrence lifecycle/full-state
governance/current-head clauses; management-and-querying's pool administration,
exact resize response and trusted detached discovery; quality-and-verification's
provider certification. R00/R02/R03/R06 remain ordering dependencies.

Pool List/Get each read one latest validated full G record. A list is internally
coherent; separate calls may observe different committed heads. W phase and G
accounting are separate. Diagnostics sample G and W independently and promise no
linearizable cross-store snapshot. Native read cuts must preserve that boundary.
Reads never grant, release, confirm, drive, repair W, bind an operation or adopt
current rival ticket IDs. Nonmutation assertions begin after initialization: first
use of an empty configured partition may legitimately commit pool definitions.

There is one important phase projection at B2. Actual G reservation can commit
while W still records Queued/empty, before its acquisition fact. PendingCommit
means those exact units are reserved; it must be discoverable before external
labels. An exact selected-governance ownership observation can establish that
pending reservation, without pretending W acquisition/activation has happened.
Use the existing internal ReadLeaseReservationAsync/ReadReservationAsync contract,
complete normalized group, immutable owner/instance/generation/fiber/scope/token,
and captured W. A mere same-holder hint or pool match cannot establish it. Legacy
proofs do not invent original W/G positions. No new public provider port or mutable
authority cache is proposed.

For activated grants, authoritative full active W tickets or R06's unique original
acquisition prefix at captured W can reconstruct incomplete lexical membership.
Preserve exact IDs/pools/units/generations/deadlines and owner routing. Known full
legacy cached facts may remain display facts; they do not become stop authority.
If an incomplete cache has no independently complete group, fail visibly rather
than present a partial group as complete. Queued with no committed grant remains
Queued/empty. LeaseLost retains original expected identities, including a missing
or replaced Y. Quarantine in a G-release/W-publication gap remains Q/null accepted
ID even though actual G capacity belongs to the rival. Confirmed Released can be
returned by token and is excluded from Outstanding.

Mutable review marks can be joined only from matching immutable ticket identities,
not an ID-only/foreign-route tuple or the rival. Preserve validated known monotone
marks, including a matching retained receipt when G has already released. Do not
derive Held, LeaseLost, Released or a confirmation from pool absence/presence.
Get(unknown) must not resolve all unrelated histories. Enumeration buffers before
its first item so supported-W integrity errors return no partial collection.

## Existing compiled evidence to freshly qualify

Historical R00 native discovery identified54 disjoint correctness identities:
Hosting GovernanceRecovery20; InMemory governance store3 plus value contracts3;
PostgreSQL governance12; SQL Server governance14; genuine exhausted-resize retry1
per relational provider. Re-discover current compiled names before freezing them.
Add the same genuine shared-store retry case for InMemory if its wrapper is absent.
Exclude explicit observational concurrent-resize bursts from correctness counts.
Do not credit compile-excluded DurableLeaseExecutionTests, old management unit
tests, or the archived hosted sweep failure test.

The existing retry case advances G through32 real competing appends, checks no
victim operation/grant/partial write, then retries the same ID successfully at+33.
Aggregate immediate conflict retries and recovery's8 retries promise no timed
delay. HostedServiceFailureBoundary/PeriodicTimer own timed failure pacing.
SQL Server logical nonmutation is distinct from its possible physical conflict-
path document save. Legacy reads must not save/migrate the state document.

## New provider schedules

Use12 logical schedules across InMemory/PostgreSql/SqlServer,36 new rows. Reuse
the actual selected-governance fixture foundations without expanding R03/R05/R06
enums. Full raw W/CP/G heads/history, original tickets and each selected public
result are retained before/after reads. Partition X1/Y2, distinct original provider
generations and1hour/2hour review deadlines make field substitutions observable.

| Schedule | Discriminating native observations |
|---|---|
| FullView | Ordinary routed/root complete grant; exact Get/fully consumed Outstanding, identity/status/tickets, detached prior snapshot, unknown-token lookup, no new history scan or W/G mutation. |
| AdmissionVisibility | Real B1 queued/zero, paused native B2 full G reservation before W acquired, B3/B4 adoption; full PendingCommit at B2 via exact G proof, unrelated blocked waiter remains Queued/zero, no author call before activation. |
| ActivePartial | Coherent historical lexical X alongside actual full active W grant; exact X+Y Get/Outstanding, real X-only review mark without W reconciliation, same group and no query write. |
| ActiveEmpty | Same source distinction with lexical empty; complete active W remains independent authority. |
| QuarantinePartial | Real no-entry termination or joined failed child, terminal active projection empty, lexical X; recover unique original full journal group before and after real G confirmation transfers to B. Retain Q until W confirmation repair; then Released Get-only. |
| QuarantineEmpty | Same with lexical empty and actual G winner absent from A; no rival membership/marks, no invented original acquisition. |
| QuarantineAge | Real failed child enters Q while parent remains live; capture time, advance clock, permit independent parent merge/terminal W update and fresh-host query; quarantine time must not become the unrelated latest update time. Old records lacking trustworthy original time remain explicitly unknown. |
| IntegrityViews | Supported W with unknown text/numeric/null phase must fail visibly, without legal Queued substitution or partial enumeration. Incomplete cache+missing/ambiguous original fails visibly. Foreign immutable G review tuple cannot mark A. Preserve LeaseLost original group. Each controlled variant is separately named; no claim normal providers write it. |
| PoolStateAndCreation | Independently expected current capacity/reserved/debt/per-request queue/deadline before marking, after marking/shrink/upsize/release; modern A/B resize response replay. Fresh original creation definitions retain resized current state; changed names/creation capacity/review fail. Initialized unknown pool/invalid capacity changes no head or operation binding. |
| LatestHead | Public cold-root List/Get/Resize consume valid latest state despite unreadable earlier business envelope; full-history physical audit stays separate. Invalid latest partition/metadata/format/checksum/business state fails, with no older fallback. Reuse existing actual-provider physical damage/legacy version tests and label injected observations honestly. |
| LegacyResizeReplay | Verified genuine older writer omitted Snapshot: record actual A Applied, apply B/change held state, seed that exact old shape and call A from a fresh host. Current fallback must not return A capacity with B's snapshot. Missing original data needs an explicit compatibility outcome; no invented historical response or silent full-history dependency. |
| ReadCut | Pause after G sample and commit independent native W/G changes before W sample; require a permitted observed-W identity/phase and original immutable group, no rival contamination, detached old results and no query mutation. This is not atomic W/G agreement. |

Add two provider-neutral real hosted sweep schedules using a controllable clock:
failure delay/next eligible periodic retry, and cancellation while the failure
delay is held. Fail a real sweep storage operation once; independently observe
timer installation, no pre-delay retry/release, exact interval after startup
failure, recovered review mark/conserved capacity and joined stop. Merely calling
CollectOnceAsync or constructing a service is not hosted-backoff evidence.

Initial baseline may be a smaller exact subset (FullView, AdmissionVisibility,
ActivePartial, PoolStateAndCreation). Unimplemented rows get no passing credit.

## Conditional repair gates and compatibility questions

No product changes precede controlled native reds plus reviewed minimal repair.
Source candidates: lexical-only diagnostics, ID-only review overlay, future
unmarked deadline omitted by ManagementSnapshot, projection UpdatedAt substituted
for quarantine entry time, unsupported phase normalized, legacy response fallback.

Quarantine time may require one additive nullable checkpoint field set in the same
native transition that first enters Q and preserved through parent writes. A
logical transition timestamp is distinct from a physical storage commit clock.
Never invent old timestamps from a later projection update. Any new Runtime.Protocol
DTO member/public-baseline delta needs its own exact reviewed additive API/wire
compatibility gate before code, with no authority/dispatch meaning or SQL migration.

The original resize response is absent in genuine older records. Latest state
cannot recover arbitrary past reserved/queue/deadline facts; existing history may
be unreadable by design. Default proposed policy is a clear nonmutating integrity/
compatibility error for exact replay without a recorded response, while current
reads, new operation IDs and known changed-intent Conflict remain supported.
Deployment compatibility preference was requested asynchronously; any migration
requirement revises this gate before implementation. Preserve current-writer
recorded Applied exactly and do not fabricate an allegedly original response.

## Models, controls and completion

Reuse existing ResourcePoolResize21 and LeaseConfirmationRace15 profiles, preserving
their historical accounting/defect limits. Native tests/controls own read decoding,
membership, timestamp and timer evidence. No new model is needed for read-only
lookups bound to observed W and existing G proof. A new coherent-snapshot retry,
read-manufactured authority or write/notification protocol reopens formal design.

Choose reachable controls after baseline: lexical group preference, unvalidated
pending G hint, wrong immutable review join, Released in Outstanding/hidden Q,
missing history accepted as complete, unknown phase normalized, future deadline
filtered, creation=current substitution, current snapshot as old resize response,
reset quarantine time, latest-to-history/older fallback and skipped timed backoff.
Require exact named native failure, two native0 flanks, all counters, raw reversible
patch and byte-exact source/HEAD restoration. No compile/timeout/skip credit.

Fresh qualification targets36new rows +54current inherited +1InMemory retry +2hosted
rows (93 pending current discovery),36 reused profiles, selected controls, affected
R03/R05/R06 and ordinary regression, exact packages/API/guard/spec successors.
Installed SQL operator journeys and final actual-HEAD hosted proof remain R08.
Fetch master at least every30minutes and before reviews/commits. Keep original
evidence and the primary checkout's unrelated dirty work intact. Peer-review and
commit coherent phases, then R07 local closeout before final R08 work.
