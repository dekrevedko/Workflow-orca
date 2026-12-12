# P05 promotion recovery qualification

The scoped schedules run against an isolated schema on PostgreSQL 17 and
SQL Server 2022. Test roots start the real provider initializer and the named
hosted service at the schedule boundary. Independent native reads capture
the committed workflow wait, governance reservation and logical outbox.

| Schedule | Evidence |
| --- | --- |
| Cold recovery | Public resize reserves the original ticket and emits its local hint. The producer is disposed with the hint still in its queue. A cold root with a distinct empty queue recovers from the operational sweep. A separate hosted continuation claims the exact committed Continue and runs the protected step after ownership confirmation. |
| Stale and competing delivery | A real earlier owner tuple is replayed after the next occurrence has a reservation. The replay changes neither committed history, governance nor logical outbox state. The current hint and a sweep independently propose adoption at the same workflow position. The first native append wins and the other returns the exact version conflict. Replaying the winning hint leaves one activation and one continuation for that occurrence. The protected body enters and returns once per iteration, with the original tickets recorded in release history. |

The prepared checkout passed four native schedule rows, six native flank
rows and all three normal InMemory release, resize and confirmed-stop rows.
Each provider also passed four source controls with before and restored
positives. The controls omit the producer enqueue, the sweep adoption, or the
hosted hint drain, or accept an obsolete hint as authority for the current
owner. Each fails its named assertion after the corresponding observed
boundary. The harness preserves the applied patches, test discovery,
compiled assembly hashes, TRX, native snapshots and source-input receipts.

The fixture loses a service provider's queue by disposal and joins the
selected hosted services. P04 owns database-process crash evidence and P08
retains final campaign qualification.

Astra 6.3 independently reran the four native schedule rows and verified
the outbox comparisons and claim chronology. The Release build passed
with warnings as errors, all 329 Infrastructure guards passed, the 12-package
feed packed, and strict OpenSpec validation passed.

Hosted qualification runs the same selections and controls against the
exact PR head. P06's package and cutover validation remains a separate gate.

[Prepared evidence archive](P05-prepared-evidence.zip) · SHA-256 b36c03d206571e44103512385547760e3ab50187c489a1ab9585b28dce8b90e3.
