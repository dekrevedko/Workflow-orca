# PostgreSQL control results

The reviewed [crosswalk](crosswalk.md) and [synchronization](sync-openspec-provenance-2026-12-22.md) landed in 80b9f231 after independent approval of tree 7215462ee8e2a2752dab1785d016ee2b07abb346. All 329 infrastructure checks and the isolated canonical guard passed. The frozen record for all subsequent checkpoints remains 367 rows, 97,364 bytes, SHA-256 e2ec0721a7dd11e3e9946135c60a033f67bfc1466310c62d2efbe2f06176664d, zero unresolved, eligible. No new public knobs or schema changes.

## Reproduction

Run from the repository root with Docker and the [pinned inputs](control-manifest.json). Use unused output directories outside the repository. Follow the [decision rule](protocol.md).

~~~powershell
$changes = 'openspec/changes'
$lab = "$changes/optimize-postgresql-workflow-storage/artifacts/lab"
$work = 'C:/codex_scratch/workflow-orca/verification'
python -B "$changes/isolate-workflow-storage-contention/artifacts/lab/candidate_storage.py" "$work/control" PostgreSql --revision 80b9f231 --suite all
python -B "$lab/profile.py" "$work/baseline" PostgreSql
python -B "$lab/summarize.py" "$work/baseline"
~~~

[All 27 schedules](control-results.json) completed with fresh connection and separate process verification. Eighteen paired barriers cover missing and existing keys, competing appends and equal and conflicting starts. Nine pressure cells hold unrelated leases while claiming and releasing eligible work. Across rounds, individual start p95 ranged from 57.12 to 78.99 ms and claim/release p95 from 6.56 to 8.97 ms. These include provider test activity on the machine. Use them for path coverage and sensitivity only. The raw records include tail plans, per-operation times, allocation, WAL and buffer work.

## Failure controls

The new storage reservation test polls actual blocking, rolls back an uncommitted insertion, cancels the second writer while blocked, reuses its single pool slot before unlock, then changes incarnation and checks existing and absent identities. Worker selection exercises locked A, its sibling, earlier B extras and later C in both two- and three-record pages. Existing provider certification, contract catalog, response fault, owner process and DAG race tests cover duplicates, conflicting inputs, missing bindings, response loss, clock rollback, takeover and reopening. Run the provider project with the corresponding class filters or run all tests for final qualification.

The instrumented export replaces no tracked product file. It times selected command sites and records per-command, commit and server statistics in the output directory. Npgsql activities include other operations and do not count packets. PostgreSQL server CPU is unavailable here. Cluster WAL views can lag. A zero delta does not establish zero WAL. Cold is the first handle per cell, not a cold OS or server. CPU and allocation cover the instrumented client process. An initial lab build referenced the removed packet control and failed before any workload. The corrected build uses driver defaults.

[Initial placement control](loaded-control.json) covers 120 verified operations including warmups. The measured interval includes waiting for output. That accounts for the extra calls relative to the earlier handle-only profile. Both placements used 104 traced Execute calls per start. First-pass 12 KiB median handles were 145.81 ms through the Windows published port and 41.07 ms inside Docker. Linux emitted the optional GSS library diagnostic and completed password authentication. Background correctness tests shared the host, so use a fresh stock run without those tests as the comparator for isolated write trials.
