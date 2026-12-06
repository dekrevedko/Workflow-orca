# G02 — competing creation

Status: all twelve native schedules and three source controls pass; final compact
evidence review pending. Base: `ded3d607` on master `b505c64f`. This is a tests-only
case: four new fixture/wrapper files, no production or existing test changes.

For each of InMemory, PostgreSQL 17 and experimental SQL Server 2022, exercise
equal/divergent integer inputs with both hosts winning. Both genuine service
roots read the same absent key and their own distinct absent proposed checkpoint,
then wait at independent forwarding append gates. Release the chosen winner,
read its committed version-1 record independently, and only then release the
loser. This forces the stale-read/unique-coordinate race; it does not claim
overlapping SQL statements or process death.

The probe records each caller's actual key/checkpoint reads and native append
start/result, forwarding each port call once. Every loser receives a native
`DAG_START_KEY_CONFLICT`, rereads the winning key and checkpoint, and returns
either the same existing handle or the exact typed conflict. Conflict fields
are compared against independently encoded input bytes and their digests; the
winning RunId comes from durable key ownership, not the public conflict variant.
Each candidate's key, input bytes and fingerprint are independently checked.

The independent port confirms one creation journal/checkpoint, unchanged winner
bytes/version after the loser, no losing checkpoint/tail, and exactly one
correctly owned unaddressed ready notice with the persisted identity/payload
format. All three child-work kinds are absent; pumps never run and neither
proposed child stream starts. Dispose both roots, then use a third root to reopen
and replay with the same descriptors. It returns the saved winner or conflict,
performs no append and creates no ready/child work. This is cold-root persistence
coverage, not an installed-package or fresh-process claim.

All twelve final rows pass with exact four-name Boolean sets per provider and
all sixteen TRX counters retained. The first fixture draft compiled incorrectly;
it is not a product failure. A first positive implementation passed twelve rows
but used an extra independent key lookup and did not observe the caller's
checkpoint reread. Astra required the actual forwarding trace above; only the
`*-final.trx` executions receive the corrected-design credit.

Three actual production source faults test the new assertions. Removing binding
comparison fails the two divergent-input cases while both equal-input rows still
pass. Misreporting an existing winner as created fails all four cases; omitting
the post-conflict winner reread fails all four. Each fault is bracketed by four
passing rows before and four after: three killed mutations, ten intended failed
rows, two unaffected mutation rows and 24 positive flank rows. No timeout,
survival, uncovered, compiler-error or ignored mutant receives passing credit.
These controls run InMemory only. The native run-store file is restored exactly
to parent bytes, SHA-256
`068410028367f5cfeab126c02e0516f7640a02f6cb4ac528cdcc04901a75ebf1`.

The first control runner stopped because it expected a dot in a nested type
name while the assertion formatter prints a plus. It restored source in finally;
the corrected runner then repeated all nine runs in `controls-final`. The
abandoned partial run receives no qualification credit. No new model is needed
for this native start-idempotency boundary. G04 covers receipt/admission ordering;
G06 and G08 retain installed/process and final-head hosted gates.
