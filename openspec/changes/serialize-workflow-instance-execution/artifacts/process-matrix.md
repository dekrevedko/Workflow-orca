# Two-process control and recovery evidence

Tasks 5.3 and 6.1 cover the separate-process schedules for AC-648, AC-649 and AC-650. The cases run against a fresh schema per row. A is the original xUnit child process. B is the controller process with its own registered engine, boot, definition registry, provider and database connections. The tests compare the PID and run nonce in the boundary marker to the launched worker. A killed child must exit abnormally. Every child allowed to finish must report exactly its selected xUnit test passing.

## Recorded inputs and results

The 2026-12-19 Windows x64 runs used .NET SDK 10.0.403, runtime 10.0.14 and product revision `997002e1bdb9c92e6a2d1071fb0b681b48b12868`. The work began at `417877ba`. Both final runs used the later revision, including the protected release check. The fixture additions had these Git blob IDs.

| File | Tested blob | Committed blob after LF normalization |
|---|---|---|
| OwnerProcessCertification.cs | `14e3330b2c5f49291daee4b06e3bd54a8a478161` | `dabfa9e6b4a537fa70e1c7595e676111930fc12e` |
| OwnerProcessCertification.Boundary.cs | `33b8c169c0f7e5acf14ff8749fb19938311d3367` | `0b3f641aa8a247e298d1b87f91e4674ab93fa6e5` |
| OwnerProcessCertification.Controller.cs | `f0c860e9278255b22be5678eaadc83ac52115915` | `9865bbdf5eb77d0939529595b396f3500eab8232` |
| OwnerProcessCertification.Controls.cs | `9be7eedc723691402cf9c7ac2299de0b970d7676` | `a63d89863be599ce9b212498c2a40a945677eeed` |
| OwnerProcessCertification.Process.cs | `6a117509ad36450d8d32d9d7546117c40010f470` | `267fe72e29485c91e70ae7f8cb3059da814c6fe0` |
| PostgreSqlOwnerProcessTests.cs | `ab8ef734d018e675688b16a97ed77cdb551b5ea3` | `de677517e43b55aefe59f19956dc1a72139d3a16` |
| SqlServerOwnerProcessTests.cs | `f355b1e251d04ac3a4856eddff03018b2a015a75` | `1c97497d6efa54fef2de1e067212063061962644` |

| Container fixture | Passed | SameVersion worker / controller PID | SameVersion workflow |
|---|---:|---|---|
| `postgres:17-alpine` | 21/21 | 127516 / 144864 | `01a29082-e827-7155-853e-3de3fcfce0ba` |
| `mcr.microsoft.com/mssql/server:2022-latest` | 21/21 | 95104 / 139424 | `01a29084-f9a5-7ffe-92df-9573b71195a7` |

Each provider produced 21 verification records for 21 distinct child PIDs. Sixteen children were killed at their selected boundaries. Five exited with a passing worker XML record. Both providers recorded 14 completed workflows, five cancellations, one forced termination and one expected business failure after expiry before entry. No controller case was skipped. AfterSubmission, BeforeReceipt, AfterReceipt, BeforeResult and SameVersion each observed two submissions of one operation. Both SameVersion histories ended at epoch 4 with two distinct dispatches and two exact physical returns.

Local console log SHA-256 digests identify the recorded runs. The generated workflow IDs and process IDs change on replay.

| Log | SHA-256 |
|---|---|
| `matrix-PostgreSql.log` | `1147256e3d1f331f04df6602873a69383d48af059c16284834194fbc30e49c50` |
| `matrix-SqlServer.log` | `f5351a1f1b9c699b0d1ab82fd9cd890c091d9540878e6e6816e1bd20f2e435e2` |

## Reproduction

Run from the worktree root with Docker available. Each test class starts its own provider fixture. Run them consecutively. The explicit worker methods are selected by their controller only.

```powershell
$env:TEMP = $env:TMP = $env:TMPDIR = 'C:\codex_scratch\tmp'
$env:DOTNET_ROOT = 'C:\codex_scratch\tools\dotnet-10.0.403'
$env:PATH = "$env:DOTNET_ROOT;$env:PATH"
$dir = 'C:\codex_scratch\workflow-orca\owner-process'
foreach ($provider in 'PostgreSql', 'SqlServer') {
    $project = "OrcaCore.Providers.$provider.Tests"
    $env:ORCA_OWNER_PROCESS_OUTPUT = "$dir/matrix-$provider-evidence"
    dotnet test "tests/$project/$project.csproj" --artifacts-path "$dir/artifacts" --filter "FullyQualifiedName~${provider}OwnerProcessTests" --logger 'console;verbosity=normal'
    if ($LASTEXITCODE) { throw "$provider process matrix failed." }
}
```

The recorded runs reused restored projects with `--no-restore`. The worker receives the connection string only through a child environment variable. Evidence files use a fresh unique directory per case. The marker, independent receiver files, optional worker result XML, stdout, stderr and `verified.json` preserve process identity and the checked outcome. The controller writes the verification record only after checking the workflow stream, checkpoint, physical evidence and scenario-specific control assertions.

## Observations required on each store

| Cases | Interruption and distinguishing checks |
|---|---|
| BeforeDispatch, AfterDispatch | A dies inside the authority transaction or immediately after it commits. B has a blocked authority operation in the first case. The first authorization is absent after rollback and present after commit. Neither case has an original body entry. |
| BeforeSubmission, AfterSubmission | The body entered in A. Before submission only B sends. After submission both send with the same operation and attempt. The independent file receiver keeps one application effect. |
| BeforeReceipt, AfterReceipt | After the body returns, kill A with a return transaction and blocked peer, then in a separate run after commit. B distinguishes the absent and persisted receipts and retries the operation with a new physical identity. |
| BeforeResult, AfterResult | The body returned and the exact receipt committed. Killing before the step-result append permits replay. Killing after the append retains A's result and B does not enter the body. |
| BeforePublication, AfterPublication | Interrupt the terminal append before or after provider success. The prior step result remains committed. Count exactly one completed event and one terminal event after recovery. |
| BeforeAcknowledgement, AfterAcknowledgement | Kill during the continuation pump immediately before or after it marks the delivery dispatched. The unacknowledged claim can be reclaimed with the next attempt. The acknowledged claim stays dispatched. Old marks and releases fail. |
| BeforeControlAppend, AfterControlAppend | Kill the requester between recording control and publishing cancellation, or after publication. Before publication, check absence immediately before the five-second acknowledgement boundary, then take over at that boundary with the 30-second activity window still open. Retain a pending cancellation until expiry and publish exactly one request. |
| ExpiredBeforeEntry | Kill after authorized dispatch with a one-minute attempt timeout. Recover past expiry with no body entry, no submission and a single failure. |
| Killed, Paused | No step or workflow deadline. Kill or suspend the entire process, request cancellation and keep it pending with valid activity. B discovers the obligation after activity expiry and cancels with physical return unknown. Resuming A allows a late exact receipt without changing the outcome. |
| LiveRollback | No deadline. Confirm the token reaches the worker and activity renews after revocation. A second drive still cannot complete cancellation. Let the body return, drop the successful store response, and hold the supervisor after its automatic retry. B discovers the return without a new workflow request. |
| Forced | Terminate during protected work. A receives the cancellation signal. Physical drain remains incomplete until the body is permitted to return. The original ticket remains quarantined across the late receipt and its duplicate. |
| SameVersion | Suspend A with the physical receipt committed and the result append pending. Reject renewal at expiry, roll the injected provider clock back one hour and reject the same renewal again. B takes the key at unchanged stream version. Resume A and reject its real result append, renewal, grant release and protected holder release. B's epoch, checkpoint and ticket survive. During B's redispatch A attempts to substitute the successor identity and submits a delayed exact duplicate. B's live invocation remains unsettled until its own return. The original ticket remains quarantined after successful replay. |
| StaleAcknowledgement | Suspend the old claimant inside the actual pump. B reclaims its expired delivery. Resume A and reject both its release and acknowledgement. B still owns the claim and finishes processing it. |

The receipt controls change the dispatch ID, attempt, operation, generation, incarnation, instance, boot and epoch independently. They also compare a delayed duplicate against the stored return time and verify unchanged terminal version and ticket inventory. A completion identified by a dispatch decision is counted separately from the synthetic resource-acquisition step.

## Scope and limits

These are bounded fault schedules with real provider transactions and separate processes. Windows suspension stops the entire test child including heartbeat threads. The test host advances the provider clock through the scoped certification seam to cross expiry boundaries. The recovery scanner uses a 50 ms test interval. These runs assume available storage, a compatible successor, advancing time and eventual scheduling. They do not measure production failover latency. The file receiver demonstrates operation-key deduplication for this test application. External systems still need their own durable receipt or fence. This matrix makes no claim about external exactly-once submission, protected work stopping merely through expiry, cross-version upgrade or provider release readiness.
