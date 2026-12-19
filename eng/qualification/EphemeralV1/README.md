# Ephemeral package soak

Run from a clean checkout in PowerShell 7. Use a short, absolute output path
and the exact prerelease or stable `1.0.0` feed, including its original checksum file. This
external .NET 10 JIT consumer loads the engine and its two Orca dependencies
from a fresh package cache. The record contains build.json and SHA256SUMS.
The pilot checks the entire feed, then verifies the three restored archives
and source paths. Keep the receipt, raw log, package record and harness together.

```powershell
$build = Get-Content "$record/build.json" -Raw | ConvertFrom-Json
./eng/qualification/EphemeralV1/Invoke-Pilot.ps1 -PackageDirectory $feed -Version $build.version -SourceCommit $build.source -EvidenceRoot $work -SoakMinutes 720
# Use the unique run directory printed by the command.
python -B eng/qualification/EphemeralV1/audit.py $run $record --minutes 720
```

The [RC2 recovery audit](../../../docs/releases/1.0.0-rc.2/recovery/README.md)
covers twelve hours on the pinned archive. For historical audits, use the
harness from the exact source in `build.json`. Receipts bind its file hashes.

A smoke run uses zero minutes and still executes two complete windows.
One continuously running host handles four waves per window. Each wave
starts six one-second delays and six two-branch parallel joins. Every
timed start is submitted again with its original key. The handle must
identify the same instance, produce the expected output, settle physically,
and finish without active waits. A separate event wait must cancel and
settle in each wave. Cancellation probes contribute to elapsed time and
receive no throughput credit.

The host retains up to 64 eligible terminal instances for at most five
minutes, sweeping every ten seconds. Each window after the first checks
that a result from the previous window has retired under count pressure.
The log includes memory samples without forcing collection. Memory is
observational. These measurements apply to bounded retention only.

Measure each 48-workflow window against 0.5 workflows per second and a
nearest-rank p95 of 25 seconds separately for timer and join workflows.
For `1.0.0`, `breachedWindows` records each miss as advisory. Prerelease
pilots still enforce these targets. Each window has a 100-second watchdog. Shutdown must
drain in 60 seconds. The audit checks the minimum elapsed duration, a
single process, every recorded instance, output, timing and final counts.
A timeout or interrupted run fails qualification. The ephemeral workload
does not exercise PostgreSQL recovery, native execution or event delivery
through an external broker.
