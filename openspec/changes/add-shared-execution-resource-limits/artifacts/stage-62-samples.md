# Packaged examples and queue reconciliation

Run the [standalone applications](../../../../eng/qualification/ExecutionResources/README.md)
from an isolated directory. Each one verifies its ledger, entry sequence or
external-effect evidence before reporting success. The package builder
checks restored archives against the selected development feed. The
measurements below are observations from individual runs, with no paired
baseline or release verdict.

## Orders

The two step types share four local slots per host. A lost acknowledgement
of the first successful save forces another physical start with the same
business identity. Every row must have the right amount and order or invoice
type. The primary key excludes duplicates. The following Ephemeral runs
used a real PostgreSQL ledger and modeled 20 ms of calculation and 5 ms of
notification around each save.

| Scope of the limit | Hosts | Peak per host | Save calls | Calculations | Business time |
|---|---:|---|---:|---:|---:|
| Save only | 1 | 4 | 10,001 | 10,000 | 10.131 s |
| Save only | 2 | 4 and 4 | 10,001 | 10,000 | 6.271 s |
| Whole operation | 1 | 4 | 10,001 | 10,001 | 117.448 s |

Each run produced 10,000 distinct postings and 10,000 notifications, with
no active calls left. Splitting allows unrelated calculation and notification
work to run while the slots are occupied. It also keeps the save retry from
repeating the calculation. A local ceiling of four allows a combined peak
of eight across two hosts.

### Durable on PostgreSQL

The full split run used the twelve-package feed built from `f2ffd925`,
one host and 10,000 workflows. Business outputs took 478.967 s. Peak was
four, with 10,001 saves, 10,000 valid rows, 10,000 calculations, 10,000
notifications and no active call left. The two-host check used 32 workflows
and reached four on each host.

**Output completion is earlier than delivery completion.** The first
post-output query found 47,373 undelivered outbox records. The sample
waited through 147 nonempty polls two seconds apart, roughly five more
minutes. It reconciled 50,003 distinct lifecycle deliveries against the
stored IDs, checked completed instances and required zero pending outbox
records, timers, ordinary waits and recoverable authorities. This one drain
does not establish stable throughput under sustained arrivals. Track
backlog age and drain separately in the endurance runs.

Three earlier diagnostic runs stopped after 3,479, 1,922 and 5,063 postings
while investigating [PostgreSQL selection costs](stage-42-recovery.md).
None counts as a completed workload.

## Other policies

| Consumer | Executed check | Result |
|---|---|---|
| Bank | Three hosts with and without killing a child inside a transaction | Both runs reconciled 64 receipts and eight balanced accounts after eight deliberate rollbacks. Peak four, active zero. The killed transaction left neither its lock nor its uncommitted receipt. |
| Rates | Total, per-lane, combined and independent limits | At a controlled minute boundary the shared window admitted ten and the four lanes admitted forty before rollover. Real-clock checks delayed the next start until at least 60 s. The combined limit kept slow calls at two and all calls at four. Independent keys reached six. The early eleventh start negative control was detected. |
| Claims | Custom local policy, priority, aging, cancellation and an injected policy fault | Canceling the urgent waiter yielded four entries instead of five. Both fault schedules retained a diagnostic and finished. |
| Render | Verified rejection and lost response to a protected operation | Rejection freed the reservation. Unknown effect kept one reservation quarantined until verified stop. Confirmation released it, replay returned `AlreadyConfirmed`, and final queued and reserved counts were zero. |

The ordinary examples demonstrate admission. Only the protected example
uses evidence to settle an uncertain effect. Keep the existing
[historical controls](stage-71-controls.md) and the
[release matrix](qualification.md) separate.
