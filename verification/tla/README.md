# TLA+ protocol verification

Use TLA+ when a requirement depends on the order of operations across callers, locks, queues, or retries. Start with a question that can be answered by exploring a small finite model. For example, can a waiter start a different instance after the first caller has already published its result?

The [engine coverage plan](../../docs/implementation/tla-verification-coverage-plan-2026-11-27.md) tracks sequential follow-up by area, starting with the ephemeral engine, including Astra 6.2 reviews and periodic master synchronization.

| Protocol | Question | Local evidence |
|---|---|---|
| [Ephemeral starts](start-idempotency/README.md) | Who can own a start key, and which result can waiting callers observe? | Complete bounded safety and progress checks, fault controls, and executable facade tests |
| [Ephemeral start-key retirement](start-key-retirement/README.md) | Which instance does a caller get if the key is retired and reused before its call returns? | Pin protection, captured replay and conflict results, late cleanup, and ordinary access through an old handle |
| [Ephemeral attempt election](ephemeral-attempt-election/README.md) | Can a timer, late observation, or wrapper failure change the elected attempt result? | Bounded safety, ten ordered witnesses, six mutations and compiled root/branch/item deadline schedules; safety-only scope |
| [Ephemeral retry and capacity](ephemeral-retry-capacity/README.md) | Can an expired attempt affect retry state, another owner's capacity or victim settlement? | Eight bounded safety layouts, seventeen ordered witnesses, ten model mutations and 61 compiled retry/capacity rows; safety-only scope |
| [Ephemeral shutdown quiescence](ephemeral-shutdown-quiescence/README.md) | Can a shutdown observer see Completed while admitted or handed-off work still needs the host? | Six factored safety layouts, fourteen ordered witnesses, nine model mutations, 141 compiled shutdown rows and two production mutation controls; safety-only scope |
| [Ephemeral resource grants](ephemeral-resource-grant/README.md) | Can an old continuation consume a replacement block or release a newer grant? | Three bounded safety frames, fifteen ordered witnesses, eight model mutations and sixteen compiled rows; three reproduced runtime defects repaired |
| [Ephemeral structured joins](ephemeral-structured-join/README.md) | Can child completion order or a parked item cause an early, reordered or repeated join? | Eight finite safety layouts, ten witnesses, six model mutations, 34 new compiled rows and three production mutation controls |
| [Ephemeral continuation ownership](ephemeral-continuation/README.md) | Can speculative registrations or later faults resurrect discharged work? | Committed metadata/timer/timeout boundaries, nine safety frames and independent negative controls |
| [Ephemeral retention eligibility](ephemeral-retention/README.md) | Can age/count cleanup cross pins, physical work or a replacement's ownership? | Three finite policy searches, ordered witnesses and a real three-generation cleanup schedule |
| [Wait ownership](wait-ownership/README.md) | Which wait owns a correlation key during handover, cancellation, and rollback? | Both targets passed contention, four key-isolation checks and fair progress at the full pilot bounds. [Results](wait-ownership/full-bound-results.md) |
| [Durable wait handoff](durable-wait-handoff/README.md) | Can two workers lose or duplicate a committed resume across a crash? | Bounded safety, conditional recovery and in-memory recovery tests |
| [Durable continuation lease expiry](durable-continuation-lease/README.md) | What can an expired worker change after a replacement claims and dispatches the record? | Fenced dispositions, terminal replay controls and a real replacement pump on in-memory, PostgreSQL and SQL Server providers |
| [Durable event versus timeout](durable-event-timeout/README.md) | Can an old timeout or redelivery of E1 affect the next wait on the same key? | Occurrence-specific arbitration, retained inbox identity and replay with a fresh pending E2 |
| [Durable step completion and timeout recovery](durable-step-outcome/README.md) | Can a late success or a stale timeout overwrite the winning step outcome after acknowledgement loss? | Bounded checks for one and two attempts and process-restart probes on both SQL providers. |
| [DAG child start during cancellation](dag-child-start-cancellation/README.md) | Can a child admitted before its parent cancelled still enter its first step after a crash? | Ordered restart cases and two-process SQL tests for cancellation after attempt admission and after body entry. The cancelled outcome survives late success. |
| [DAG child join and parent cancellation](dag-child-join/README.md) | Can later parent cancellation change how a child's terminal fact is first joined or replayed? | Source and reference checks pass. Both restart schedules preserve the independent cancellation and acknowledge one join on PostgreSQL and SQL Server. |
| [Prepared DAG input and admission](dag-prepared-admission/README.md) | When does a scheduler discard or retain a prepared receipt, and which native version/fence/capacity authorizes its input/start commit? | Two bounded graph layouts, separate scheduler/direct/captured entry paths, real cross-coordinator receipt checks and layered model controls. Results and exact limits live in `dag-coverage/G04-evidence.json`. |
| [Durable resource grant rollback](durable-resource-grant/README.md) | Can a losing workflow append release the winning worker's ticket? | The winner retains its ticket. TLC and both SQL providers exercise adoption, exact compensation, and stale admission after closure. |
| [Late protected step and lease release](late-protected-step-lease-release/README.md) | Can a cancelled holder submit after its ticket transfers to a waiter? | Causal stop, resource fencing, and an unsafe empty-lookup control on PostgreSQL and SQL Server |
| [Competing durable grant wakes](durable-resource-grant-wake/README.md) | Can event ingress and a fresh re-drive both activate the same promoted waiter? | Two-host schedules, stream-version arbitration and exact ticket ownership |
| [Quarantined lease confirmation](lease-confirmation-race/README.md) | After one confirmer commits the release and dies, which confirmation ID does its rival publish? | The workflow publishes the ID from the winning receipt. TLC and both SQL providers check that a stale confirmer leaves its ID unbound and the waiter receives one grant. |
| [Resource pool resize](resource-pool-resize/README.md) | Can an upward resize strand the partition FIFO or promote a closed owner? | The resize and eligible grants commit together under the partition and workflow fences. |

Run the checks from the repository root with PowerShell 7 on Windows or Linux x64.

```powershell
./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory verification/tla/start-idempotency -ModuleName StartIdempotency
./scripts/verification/Invoke-WaitOwnershipModelCheck.ps1 -Profile 'Handover*'
./scripts/verification/Invoke-TlaModelCheck.ps1 -ModelDirectory verification/tla/durable-wait-handoff -ModuleName DurableWaitHandoff
```

The runner invokes the checksum-pinned JRE by its private path under `.codex-run/tla-tools`. The CI workflows use the same bootstrap. The development dependencies and their official download URLs are in [toolchain.json](toolchain.json).

When changing a modeled protocol, update its transitions and linked tests together. Record where the implementation admits competing operations, the bounds of the model, and any fairness assumptions. Keep the property independent of the transition that should enforce it. Check that an injected defect violates the expected property and reproduce actionable traces against the actual code.

A normal profile passes when TLC completes the search. A witness intentionally violates a named “unreachable” predicate to produce a trace. A timeout leaves the result inconclusive. Each run saves its configuration, command, trace, counts and classifications in the output directory. CI uploads these alongside the C# results.

See the [requirements alignment review and next model candidates](alignment-review.md).

The [ephemeral area record](ephemeral-coverage/area-coverage-2026-11-27.md) links all cases and limits. [Maintained qualification entry points](ephemeral-coverage/qualification.md) verify the registered216 model profiles and required runtime identities; fresh evidence directories are mandatory.
