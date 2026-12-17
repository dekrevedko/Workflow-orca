# Document approval and subscriber delivery

Run a document intake queue through the packaged durable, DAG and ephemeral engines.
Each batch submits four documents concurrently. The controller resubmits every
DAG start with the same key and verifies the run identity.

| Document | Amount | Restricted | Signed | Expected decision |
| --- | ---: | --- | --- | --- |
| Within authority | 5,000 | No | Yes | Approved |
| Above authority | 5,001 | No | Yes | Declined |
| Restricted content | 120 | Yes | Yes | Blocked |
| Unsigned | 100 | No | No | Needs signature |

## Event sequence

1. Three independent durable DAG children publish typed review requests and
   wait for their own responses. The manager, compliance and signature checks
   run on a separate ephemeral engine with 240, 120 and 40 ms timers.
2. The synthetic transport returns a retryable connection failure before
   accepting the first document's manager request. The durable outbox must
   retry. The callback client submits the three responses concurrently with
   0, 25 or 50 ms of deterministic network delay. It replays every event ID
   and expects a duplicate disposition.
3. A fourth node joins the three results. It checks document and reviewer
   identity, applies the approval policy and publishes a decision. The sink
   uses a PostgreSQL primary key on document ID and a unique event ID. It
   withholds the first approved decision's acknowledgement **after commit**.
   The retry must increment the delivery count without changing the outcome
   or creating a second business effect.
4. Two subscriber workflows register before the batch closes. A correlated
   command activates audit. One definition fan-out event carries the stored
   decisions to both subscribers. The notification workflow activates only
   after audit completes, exercising buffered delivery. Both subscriber IDs
   must match the original fan-out snapshot and both inbox targets must reach
   `Applied`. Repeating the fan-out must return a duplicate.

This uses real workflow waits, PostgreSQL, callbacks, inbox records and outbox
retries. People, policy checks and network faults are simulated. The document
table shares the disposable server with Orca and uses a separate transaction.
The checks cover this workload in one application process. They do not establish
external broker delivery, production compliance, process recovery or capacity.

## Run against a pinned archive

Use PowerShell 7, Docker with Linux containers, Python 3.10+ and the repository
SDK. Unpack the original twelve-package archive with its checksum file into
`$feed`. Use the corresponding record containing `build.json` and `SHA256SUMS`.
The script restores into an isolated cache, verifies the ten Orca packages used
by the application and starts PostgreSQL 17.10 through Testcontainers. It only
uses a disposable database.

```powershell
$pilot = 'eng/qualification/DocumentApproval'
$record = 'docs/releases/1.0.0-rc.2/hosted'
$build = Get-Content "$record/build.json" -Raw | ConvertFrom-Json
$work = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
& "$pilot/Invoke-Pilot.ps1" -PackageDirectory $feed -Version $build.version -SourceCommit $build.source -EvidenceRoot $work -Batches 2 -SoakMinutes 1
$run = (Get-Item "$work/doc-*").FullName
python -B "$pilot/audit.py" $run $record --batches 2 --minutes 1
python -B "$pilot/test_audit.py" $run
```

The pilot completes whole batches until both minimums are met. Each batch has
a three-minute watchdog. For an extended campaign supply `-SoakMinutes 720`
and audit with `--minutes 720` on a host that stays awake. Keep the emitted
receipt and raw log together. The audit verifies the package and harness
hashes, identities, outcomes, retry counts, fan-out order and elapsed time.
The negative controls corrupt copies of the log in memory. This scenario has
its own acceptance criteria and cannot replace either reference engine soak.
