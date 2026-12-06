# G05 — addressed observation

Status: local execution complete, final compact evidence review pending.
Base `f9cb92e0`, integrated master `90dbb335`. Tests-only change: one shared
native recipient-replacement schedule and one entry point per provider.

All three new identities pass on InMemory, PostgreSQL 17 and experimental SQL
Server 2022. A's live V2 claim retains its subscription after unsubscribe and
rejects B's different recipient. Native time crosses the requested ten-second
claim lease; actual prune removes A's row and wake before B registers the same
ID at V2. V3 produces B's addressed wake. Late A unsubscribe and three stale
settlement calls leave B active and claimed. Releasing B's original attempt and
actually reclaiming it proves unchanged payload/coordinates and attempt 1 to 2;
old B attempt calls are rejected. After current acknowledgement, V4 produces a
fresh B wake. A cannot claim that pending notice. Actual business-start IDs and
bytes survive. Checkpoint version/bytes and journal are unchanged at read/cleanup
cuts. All nine actual V2/V3/V4 IDs were independently recomputed by Astra.

| Fresh selection | Passed |
| --- | ---: |
| InMemory native observer/first-usable/capacity/cleanup | 8 |
| PostgreSQL native equivalent | 10 |
| SQL Server native equivalent | 10 |
| Public terminal registration cuts, denied shared read, fault/reconcile wait | 7 |
| Public observer sharing, last unsubscribe, capacity denial and shared timer | 10 |
| Existing addressed-observer process-death controllers, one per SQL provider | 2 |
| Distinct total | 47 |

Exactly three native identities are new. The other 44 are fresh executions of
existing coverage. All actual rows pass, with no skipped/empty selections and all
sixteen counters retained. The ten observer methods/parameters have a separate
compiled discovery receipt: their source filename differs from their partial
class name, so the initial class-name filter selected only the seven other rows;
the subsequent exact-method selection executes all ten required rows.

Two independent InMemory source controls disable only recipient matching on
unsubscribe or live-claim retention during prune. Each fails the new row while
the existing delivery/payload-history flank passes. Before/after restoration gives
eight passing flank rows. Totals: two killed controls, two intended failed rows,
two unaffected mutation rows. Source is restored exactly to parent Git bytes.
The recipient fault expires B after delayed A cleanup. The live-prune fault removes
A during unsubscribe; TRX reports expected 1/actual 0 at the async statistics
sequence point. The frozen straight-line assertion order identifies the expired
row count as the first failure; TRX does not name that field or demonstrate a
later old-state assertion. Two partial classifier attempts and the extra retained
before run earn no credit. Final evidence uses only six declared complete runs.

This is a provider-contract reuse schedule, not a public UUID-reuse promise or
arbitrary purge ABA guarantee. A and B notice IDs differ by parent version;
same-record attempt fencing has separate existing coverage. Provider child-start
fixtures use native test intents, not public child execution. The two inherited
process controllers demand their exact cut marker, a live process before kill
and a fresh recovery phase; their green rows are separate from installed public
package recovery. Their temporary state files/PID receipts are not retained, so
this packet does not claim independently recorded PIDs. No new finite model or
production fix was necessary. Whole-area final-source/hosted gates remain G07/G08.
