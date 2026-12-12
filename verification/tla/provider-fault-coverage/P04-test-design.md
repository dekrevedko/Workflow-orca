# P04 — native database-engine crash and retained claim authority

Design checkpoint: `8b6f7aafdcb7f549cca087f96e5aebab7bbd2eb2`.
Status: prospective. No database reboot or P04 pass is credited yet.

## Two native controllers

Add one separately compiled controller per relational provider. Each owns its
own disposable container and named data volume; never stop the shared SQL test
collection or an existing developer container. Retain actual container/image ID,
volume mount/name, engine version and database identity in the native receipt.

The original client is a live provider object inside the identified xUnit test
process, not a deployed child host. Retain PID, process birth time and nonce
before/during/after the outage. Keep that client A alive while creating fresh
provider/physical connections B after recovery. Do not call this application
worker death, host replacement or an installed-binary deployment.

Seed one real public START using the P02 post-native-commit/pre-reply seeder.
Retain key, instance, definition/input binding, original start fact and the
actual serialized Continue ID/payload; its author body must not run. Preserve
an unrelated committed workflow canary with W/checkpoint/inbox/projection/timer,
and a nonempty governance journal with exact sequence/bytes/checksums. The latter
proves provider journal retention, not a physical resource job or decoded ticket
obligation. A fixture-owned marker GUID lives in the selected durable database.

Claim the selected actual Continue through client A at explicit request time T0
with a positive bounded lease. Verify native state Claimed, attempt one, payload
and exact stored expiry. No pumps run before the restart-only cold comparison.

## A real database process cut

Stage one other real candidate workflow transaction before COMMIT, using P01's
tagged PG before-commit gate or SQL AFTER-document-write/native application-lock
gate. Independently observe its actual backend/SPID, transaction and intended
staged write cut. Capture the cold committed baseline before staging (a SQL
read can otherwise block behind the writer). Keep that managed request alive.

After verifying the exact owned container ID, issue Docker `kill --signal=KILL`
to that container only. Retain actual child command/exits and native inspect
state proving non-running/exit 137. This is a database-process crash and recovery
test, not a graceful drain or simulated connection reconnect. While it is down,
a bounded fresh nonpooled login/read must actually fail with a database/transport
diagnostic; timeout by itself is not the outage oracle. Release the PG managed
gate after the engine is dead, and join the original writer's actual native
failure. Do not count setup/cancellation/assertion failures as native interruption.

Restart that same container using the retained named volume. Require changed
PG `pg_postmaster_start_time()` or SQL `sqlserver_start_time`, and unchanged
PG system identifier plus selected database/OID/marker, or SQL user-database
GUID/name/marker. Record fresh native session identity as supplemental evidence;
a changed connection PID/SPID alone cannot establish an engine reboot.

Before any mutation, claim or pump, a separate cold native read must equal the
complete pre-crash committed frame: original W/start/key, canary checkpoint and
all component rows, governance journal/history, inbox and claimed outbox attempt,
payload and stored expiry. The separately staged candidate must be absent. Only
after this comparison may ordinary provider initialization/readback or recovery
operations run. No cross-port atomicity or uncertain COMMIT acknowledgment is
inferred from this definitely-uncommitted transaction.

## Claim expiry and cold public recovery

Client B submits a real claim at the persisted A expiry minus one representable
second; it must get no selected record. At the stored expiry it reclaims the
same ID/payload as attempt two. These are explicit claim-request clock inputs,
not a claim that ten wall-clock minutes elapsed during the test.

While B owns the nonterminal record, the still-live original client A must fail
both stale release and stale mark with attempt one. Verify B's state/attempt and
the original workflow/governance authority remain intact; do not test stale
rejection only after terminal disposition. B's current mark must work after
recovery. A cold public StartOrGet retry of the original key/input may drive the
retained admitted instance exactly once, with output 42, original origin/key,
one completion/terminal fact and a complete native terminal checkpoint. Mark
the owned Continue dispatched only after that actual public progression.

This separates provider claim/disposition fencing from public-driven workflow
recovery. It does not substitute for P05's ordinary hosted sweep or P07's
installed restore/resume. SQL empty or rejected mutating port calls can advance
the storage document revision/updated_at; compare full raw rows across the
restart-only interval, then exact logical payload/attempt/facts across those
non-applying calls. Do not incorrectly require a physical revision no-op.

## Meaningful controls and qualification

The engine-identity oracle must reject a real second connection to the same
still-running engine as a reboot. The same-store oracle must reject an actual
independently seeded wrong database/marker. Restore positive observations.
Remove the real release and mark stale-attempt comparators independently for
each provider in isolated source candidates; require the named stale-owner
assertion to fail while B owns the record, then restore passing native flanks.
Empty fixtures, wrong native stage,
unchanged boot, absent marker/mount, a successful outage read, or already-terminal
stale tests receive no P04 credit.

Retain exact compiled ownership/selection, full stable source inputs, actual
commands/exits, all sixteen TRX counters, native identity/state/work frames and
joined cleanup. Cleanup uses fresh bounded tokens and deletes only owned test
resources. Review native implementation/evidence with Astra 6.2 before the phase
commit. Reuse the existing continuation-lease model for attempt fencing; native
engine-crash evidence is empirical. No new protocol/model, generic exactly-once,
physical resource settlement, backup, HA, RPO/RTO or production operation is
authorized by this design.
