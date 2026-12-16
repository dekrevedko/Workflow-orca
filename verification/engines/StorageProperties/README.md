# Governance storage verification

Run `lake build` in verification/lean and then `./Invoke-DurableChecks.ps1`.
From the repository root run `dotnet run -c Release --project verification/engines/StorageProperties -- --postgres`
with Linux containers enabled.

[Storage.lean](../../lean/Orca/Storage.lean) proves the one-based anchor
partition, shared splice reconstruction for any matching slice, and ordered
replay with last-record agreement within one anchor group. Matching bytes
are a precondition. The proof abstracts from the encoder's match heuristic,
header parsing, SHA-256, SQL and physical storage.

FsCheck exercises the production encoder and decoder. For shared rows it
sends the actual header fields, anchor and literal bytes to Lean and compares
the output with the original payload. Full rows are checked directly.
The CLI also checks a fixed shared-format fixture and malformed inputs.
A shifted anchor must fail and shrink. The PostgreSQL run uses a disposable
database, reads the latest record and full history through fresh data sources
after each seeded batch, and inspects physical row formats and literal bytes.
It exercises reconnects and group crossings. Process loss is covered separately
for workflow commits by [CommitRecovery](../CommitRecovery/README.md).
