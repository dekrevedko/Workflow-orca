# Authoritative public StartedAt — focused local checkpoint

Astra 6.2 approved the bounded facade implementation, final fixture and actual
control/full-engine evidence on 2026-12-05. Same-authoring-session technical
review. This is a product behavior repair discovered by G06, not installed
package or whole-area completion.

| Exact source | SHA-256 |
| --- | --- |
| DurableWorkflowFacade.cs | `3cc883b8c8e4d5e0c5a6704598740118f57fac65cae484ffba876212ba9f4fbf` |
| DurableStartTimestampTests.cs | `805e422b347c0b16497373c7ee0b1ef80270286c6ca9681ca81cfcb905c13080` |

First snapshot reads the current projection, then resolves the first committed
same-instance WorkflowStarted event, validates its definition ID/version and
uniqueness, and remembers only its timestamp on the handle. It accepts legacy
missing fingerprint metadata. Provider I/O/cancellation is not memoized; locks
contain no provider work. Commands/start/reopen/driver paths remain unchanged.
Concurrent initial snapshots may each read the full stream. Every snapshot still
requires a current projection; CompletedAt remains terminal projection metadata.
Raw projection/aggregate creation dates are outside this bounded repair.

The nine focused cases cover independent committed origin despite a deliberately
stale summary, replay/reopen and terminal time, cached-read behavior, absent
projection after caching, I/O/cancellation retry, five missing/wrong/duplicate
origin schedules and a legacy start without a fingerprint. One unit fixture
deliberately applies a terminal projection; it does not claim native completion.

Exact final-fixture controls run before/one-return-date-mutant/after. Both native
zero flanks pass all nine names. The mutant returns snapshot.CreatedAt and has
native exit one: only the committed-origin assertion fails, observing exactly
one hour too late; eight other rows pass. Thus one killed fault, one intended
failed row, eight unaffected mutation rows and eighteen passing flank rows.
Production source restores byte-for-byte. Astra independently reproduced the
single replacement and checked all hashes/names/sixteen counters/native exits.

The complete durable-engine suite passes 275 unique names, all nine focused
cases included, all other counters zero. Its TRX SHA-256 is
`8bbc75dd8ea4e03d1b037ac764d7ae8b2d465005db4161be7dae6a6c8bbe6f93`.
Product/test inputs are the `03bd6733` parent plus the two exact source files.
The subsequent `32ee6d5c` commit changes only the already reviewed G07 plan;
no final clean-HEAD qualification is inferred from it. Initial diagnostic red
8-fail/1-pass execution used an earlier notification-hub lifetime fixture and
remains diagnostic only; the exact final-fixture control is the causal proof.

Broader Hosting compatibility and installed PostgreSQL/experimental SQL Server
journeys, current package provenance and final-head hosted checks remain separate
gates. Their eventual receipts must identify the actual rebuilt packages/source.
