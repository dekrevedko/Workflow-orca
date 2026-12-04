# A replacement DAG scheduler honors its lower admission limit

Base `a5303b08`. A scheduler with a node limit of two admits two children
that each commit a durable event wait. A new scheduler with a limit of one
reopens the run and retains both child identities and wait registrations.
The ready third node has no input or child.

The replacement accepts a real direct event for the first child and the
provider records its join. After discovery attempts and a separate marker
mapping, the remaining parked child still occupies the replacement's only
slot. The third mapper has never been called. Only after the second child
joins does the third start, register its wait and complete once. The
persisted admission order is 0, 1, 2.

The Release build, strict OpenSpec, and exact developer test inventory
check passed. The existing-slot and lowered-limit case passed in memory,
on PostgreSQL and on experimental SQL Server. This adds changing-owner
capacity evidence for DG-P06 and DG-P16. Direct stale-turn and changing
captured-limit checks remain separate.
