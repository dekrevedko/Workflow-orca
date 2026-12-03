# Public DAG snapshot while the first child is admitted

Base `e527723e`. The existing stale-rank scenario now reads the public
handle while the first child is still running, one independent node is
ready and the dependent is pending. It compares the run identity,
definition binding, timestamps and authored positions to the registered
plan and durable checkpoint. The snapshot exposes the running child ID,
input fingerprint and dependency IDs with no terminal time, output or
failure. The ready and pending nodes do not expose a child or mapped input.

The Release build and the shared stale-rank case passed in memory, on
PostgreSQL and on experimental SQL Server. This adds DG-P18's public
Running projection and snapshot shape to the existing durable state,
checkpoint and transition evidence.
