# Governance across ownership changes

Task 5.4 covers the bounded schedules below for DR-038, AC-650 and AC-651. They use the production workflow store, serialized governance aggregate, native guarded provider writes and independent service roots. The submitter stays alive through the handoff. A provider clock or an accepted control supersedes its grant. The original call resumes only after the peer has reached the specified boundary. These schedules run in one process. The [process matrix](process-matrix.md) records separate workers and killed processes.

## Cold queue and reservation

[Governance_ColdOwnership](../../../../tests/OrcaCore.ProviderCertification/DurableResourceGrantRaceCertification.ColdOwnership.cs) runs all eight combinations of release or resize, cancellation or workflow deadline, and stop first or reservation first. A blocker owns two X units. Two actual queued workflows each need a unit of X and a unit of Y. Each workflow has a distinct protection token. A fresh reader consumes any initial wake before the race. Both queues retain the same ordered waiter identities. The releasing or resizing root has no execution grant.

The test pauses the detached decision at the provider's guarded append. A separate owner either commits a control and loses the opportunity to advance the workflow or observes its precise deadline. Both workflow stream positions stay fixed. The deadline case persists the time observation under the native workflow lock so that a governance transaction observing an earlier clock must retain the time floor.

| Order | Required history |
|---|---|
| Stop or deadline first | The stale vector conflicts. The retry applies the capacity change with both waiters still queued and no partial ticket. The head becomes discoverable. A replacement withdraws the exact head with an empty receipt, then both successor tickets can be reserved. |
| Reservation first | Both groups receive whole tickets in FIFO generation order. Control or deadline intervenes before activation. A replacement releases the first pair with its exact receipt. The second pair keeps its original identities and generations. |
| Both orders | A raw holder-key release fails. The stopped body never enters. A recoverable successor wake leads to one body completion and matching acquisition and release history. Evidence survives a premature purge and reuse of the diagnostic holder key by an unscoped request. After the authority's irreversible retirement transition, a second purge is a no-op and the successor receipt survives. |

The retirement check exercises the provider authority transition directly after verifying maintenance eligibility. The [writer audit](writer-audit.md) covers the maintenance entry points. The existing resize fixtures now hold a stopped position until explicit withdrawal. They still check the non-fitting live head, disjoint follower, generation order and exact original tickets. The recovery and management setups acquire a test owner for their protected releases.

## Live submitter

[Governance_LiveOwnership](../../../../tests/OrcaCore.ProviderCertification/DurableResourceGrantRaceCertification.LiveOwnership.cs) requires a newer owner epoch in every case. The successor is a second workflow requiring the whole pair. It must enter once and leave both pools entirely free. Physical cases check a single protected dispatch and the exact durable return for that same identity. A raw release using the observable holder key must fail before takeover.

| Schedule | Observation |
|---|---|
| `DrainLedger77` | A rival driver cannot duplicate a live entry. Pause the first worker after a successful release and before acknowledgement. A new owner completes the ledger entry exactly once and the next invoice drains the pair. |
| `CancelBody90` | A remote cancellation reaches the physical token. The workflow remains cancellation-requested with no return receipt while the body is blocked. Its late success cannot publish. Exact trusted confirmation and an idempotent replay settle retained capacity. |
| `LostLedger98` | Cross both the last leased step deadline and the owner window. The replacement publishes `WF-STEP-TIMEOUT` while the original body is still blocked. The quarantined pair cannot transfer until trusted confirmation after actual return. |
| `CancelWait105And127` | Pause after the wait-only registration. Mark X for review. List and targeted diagnostics agree that Y stays unmarked, both tickets remain held and a stop confirmation cannot reclaim live work. Cancellation of this verified structural wait releases both tickets to the next invoice. |
| `FailPair128` | Observe the elected failure before release, then pause after the exact pair receipt and before publication. Early evidence purge fails. A fresh owner publishes the original `INVALID` error without reentry. |
| `MatchPayment129` | Pause an actual public snapshot after reading the old projection. A new owner delivers the version 2 payment and completes. The resumed snapshot must show completion with no stale wait. |
| `QueuedDeadline133` | Pause with a committed queued demand in both pools. Before withdrawal both positions remain ordered. After withdrawal the empty receipt exists while the workflow is still nonterminal. Only then may timeout and `CancelledBeforeGrant` become visible. |
| `ChildExpiry` | A replacement observes an expired protected child. The parent callback checks the already committed failed child and same-checkpoint quarantine, plus the sibling success. Parent completion cannot free the original pair. |

These are targeted reproductions of the ownership boundaries. They do not substitute for the [original workload runs](../../../../docs/releases/1.0.0-rc.2/continuations/README.md) or the [integration scenarios](issue-coverage.md). In particular the ledger case exercises one handoff and one successor. A paused live reader does not establish arbitrary process failure behavior or external exactly-once effects.

## Run record

Windows x64, 2026-12-19, .NET SDK 10.0.403, Release, production revision `997002e1bdb9c92e6a2d1071fb0b681b48b12868`. The [cold fixture](../../../../tests/OrcaCore.ProviderCertification/DurableResourceGrantRaceCertification.ColdOwnership.cs) has Git blob `9081f77c4c6f0b4ecca3abeeefbb658b41145562`. The [live fixture](../../../../tests/OrcaCore.ProviderCertification/DurableResourceGrantRaceCertification.LiveOwnership.cs) has blob `13564f43155e4e34511ebc7b4afa2a003fe38525`. The wrapper files only changed their final newline after the run.

The following InMemory negative controls were recorded during implementation. The first run exposed out-of-order transfer. After blocking that transfer, consuming the initial enqueue wake exposed a missing recovery wake. After both fixes, the direct release checks exposed a missing owner check. These are successive failures against earlier implementations, each with its own test revision.

| Log | Observed failure | SHA-256 |
|---|---|---|
| `fifo-red-mem.log` | All four stop-first cases gave tickets to the follower before withdrawal. | `8ac36fa0b2d5fb06447d4bce6ddab6df06dcd9fa965dbb39dbef82e86f7bb0ab` |
| `idle-red-mem.log` | All four stop-first cases lacked an immediately discoverable head. | `08313b1c6c32ab91714b8fa7c26f68978972f68587beb29411d67b435d38321b` |
| `grant-red-mem.log` | All eight cases accepted release with only a holder key. | `87b62239cc90d4a8324f7d7956afcda0ad819936cdf936363c91b2ba178484a8` |

The [aggregate](../../../../src/OrcaCore.Durable.Hosting/ResourceLeases/SerializedResourceGovernanceAggregate.cs) stops promotion at an ineligible head and checks the protected release target. It retains scoped evidence until retirement. [CanReserve](../../../../src/OrcaCore.Provider.Abstractions/InstanceAuthority.cs) records the wake, and [GovernanceFence](../../../../src/OrcaCore.Provider.Abstractions/GovernanceFence.cs) revalidates authority under the provider lock. Manual unprotected transfers, cold guarded promotion and explicit stop confirmation have different entry conditions. Opaque provider bytes remain an implementation port for trusted writers.

The final positive runs include the following logs. Each count includes the relevant rows in that run only. The log digests identify local evidence and will vary on replay.

| Log | Coverage and passing count | SHA-256 |
|---|---|---|
| `final-mem.log` | Live and cold cases, resize, stopped reservations, settlement and ownership, 85/85 | `9ec936ba942aad3c6c253d7ea58e8888167d587c0c607640bcac50780d35ecba` |
| `management-mem.log` | Resource management, 13/13 | `8ee16f45719ee68a0233f9d81c273c63b8a00fbc0c07eb0309fcddb3ca717b01` |
| `governance-Hosting.log` | Hosting governance recovery, 22/22 | `398616b45d29a713ea23312d8849f7c766538c3c306f4deee659c53669177b24` |
| `live6-PostgreSql.log` | Live submitter, 8/8 | `79cd16f9a11c052a5fac13a5947c330d8a52aca0097cd33feec9938779331698` |
| `live6-SqlServer.log` | Live submitter, 8/8 | `f2e588b6cf7e1438fb23c473ca16ca9780d31c79a0eac6c7f7c87a3acde5e8b8` |
| `fifo-final-PostgreSql.log` | Cold ownership and mixed-pool resize, 12/12 | `bcad6cf70c071f3c49912a7e416b3ef27d6bb51db52e19e909b72930eeed0eed` |
| `receipt-SqlServer.log` | Cold ownership and mixed-pool resize, 12/12 | `4d4929cf2e7bec0d38d4996377b506254e986ab23b7c681e69626d77efae7ba0` |
| `races-final-SqlServer.log` | FIFO races, 3/3 | `1f32e04b436a3abd2af1989a1e549f2c1e83643da6004d154d604113b9605c45` |
| `management-PostgreSql.log` | Resource management, 13/13 | `9ee4192c6861f1902cdee6d442c9acf86c4030e2eee95071fab231207018d92d` |
| `management-SqlServer.log` | Resource management, 13/13 | `f318934f2c3b822830b985936978248f4321830b1068981c8b7339ecd779c870` |

Reproduce the 48 ownership rows by running the following from the repository root with the pinned SDK and Docker. Separate invocations keep the live and cold database fixtures independent.

```powershell
$env:TEMP=$env:TMP=$env:TMPDIR='C:\codex_scratch\tmp'
$artifacts = 'C:\codex_scratch\workflow-orca\owner-governance'
foreach ($project in 'ProviderCertification', 'Providers.PostgreSql.Tests', 'Providers.SqlServer.Tests') {
    foreach ($cut in 'Governance_ColdOwnership', 'Governance_LiveOwnership') {
        dotnet test "tests/OrcaCore.$project" -c Release --artifacts-path "$artifacts/$project" --filter "FullyQualifiedName~$cut"
        if ($LASTEXITCODE -ne 0) { throw "Failure in $project $cut" }
    }
}
```

The wider checks used the same command with `ResourceQueueResizeTests`, `ResourceResize_FifoRace`, `ResourceManagement_Protocol` and, in memory, `StoppedReservationRecoveryTests`, `ResourceSettlement_Protocol` and `ResourceOwnership_Protocol`. Hosting used `GovernanceRecoveryTests` in `tests/OrcaCore.Hosting.Tests`. This record reports schedule evidence only. It does not approve production deployment or a provider support tier.
