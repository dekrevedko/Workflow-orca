# PostgreSQL subscription certification

This local run used .NET SDK 10.0.403, Release, and Docker PostgreSQL 17 Alpine. It exercised the subscription implementation in the worktree over `61d669a4`. The two provider connections have separate data sources. The measurements are single samples from one workstation running other tests.

## Reproduce

```powershell
dotnet test tests/OrcaCore.Providers.PostgreSql.Tests/OrcaCore.Providers.PostgreSql.Tests.csproj -c Release --filter "FullyQualifiedName~Subscription|FullyQualifiedName~InitializationFaultTests|FullyQualifiedName~DefinitionFanoutInbox|FullyQualifiedName~StartOrDeliverInbox|FullyQualifiedName~WorkerSelection|FullyQualifiedName~InboxStore|FullyQualifiedName~CorrelationInbox|FullyQualifiedName~DirectInbox" --logger trx
```

The initial filter ran 18 tests. All passed with zero skips. The three initialization fault records also passed `scripts/verification/provider_initialization_validation.py` against the 31-table PostgreSQL catalog. The pinned source digest for the unreleased `001_initial.sql` is `ca3846d88ffe6a7d4cb89c31f0fe5b3722201413cf528c4d9a2d5011c41883fa`. The normalized catalog digest is `db3272db3f2a983504e1e08c5e0601235606c301a75120985be43db8d9a4d960`.

## What the tests checked

- `RegistrationRollbackAndTerminalRacePreserveIndependentDeliveries` stages all Init writes, injects a failure, and verifies an unchanged pre-Init fanout reservation and an empty shared audience. It then holds a real append open and observes an ungranted audience lock in `pg_locks`. After commit the recipient appears. Under the terminal interleaving the recipient disappears. A duplicate of an earlier empty acceptance remains empty.
- The same test restores a typed wait and sequence through the other connection. It verifies the oldest eligible delivery across two different contracts and correlations, preserved reservation identity, failed stale application, reply-definition exclusion, incompatible wire digest and exact correlation rejection. It records one retry on a shared target and retires the instance. The applied sibling keeps its wait binding, the failed copy keeps its count and timestamps, and the unbound reply remains independently pending.
- `FullAudienceAndBackpressureAreAtomic` fills a single recipient to 1,024 pending copies. A duplicate still resolves and a new event creates no receipt. Poisoning one copy frees a slot. The test then creates 1,023 more initialized recipients by provider append. An extra reply exceeds the global cap. A full recipient blocks the entire 1,024-copy acceptance until a slot opens. Two connections race the same event and recover one acceptance, one duplicate, the same frozen membership and 1,024 distinct identities.
- `FourParkedObserversAndOneEarlyReply` exercises the public Durable API. Four parked observers apply independent copies. A later observer receives only a subsequent reversal. The invoice workflow claims the original pending reply. The run also covers direct lifecycle exclusion, legacy definition fanout, start ownership and restart, provider initialization and worker selection.

The later subscription backlog query groups only received copies bound to a subscription. The follow-up run of the registration race and worker skew tests passed both cases. It checked the activation key, oldest acceptance, count, eligibility with and without a required reader, aggregate mode and disappearance on terminal cleanup.

The post-review filter covering subscriptions, legacy fanout and direct inbox passed seven tests, including the new `InitReleasesOnlyOrdinaryFanoutReservations` case. It fills 1,024 pending reservations before Init while a direct receipt exists. The checkpoint assigns 1,023 matching copies and releases the unrelated reservation. The public store accepts one combined event into the last slot and preserves the independent reply. A full shared queue still admits ordinary fanout and refuses both shared acceptance and matching fanout.

## Observed costs

| Operation | Sample |
|---|---:|
| One cold single-target acceptance | 33.79 ms |
| 1,024 sequential single-target acceptances including the cold one | 6,271.80 ms |
| 1,024 destinations plus a concurrent duplicate, both calls returned | 132.35 ms |
| Read all 1,024 retained copies of this event | 2.31 ms |
| Four public deliveries and an unbound reply, including inline work | 673.51 ms |
| 1,024 target tuples measured with `pg_column_size` | 258,048 bytes |
| 2,048 membership rows including indexes measured with `pg_total_relation_size` | 622,592 bytes |

The target tuple figure excludes the single shared envelope, route revisions, index pages and WAL. The membership figure includes allocation overhead. These samples cannot establish a production throughput or latency objective.

## Boundaries and rollout

Membership writers use a compatible row-exclusive table lock. One audience snapshot uses a share-row-exclusive lock before reading the indexed membership and capacity predicates, including the empty set. This serializes fanout and shared acceptance per provider schema and can delay projection writers during large snapshots. Exact text rechecks handle hash collisions. Ordinary application of a delivery still compares the route revision and instance authority.

Run a fresh provider schema for this unreleased migration. The digest-mismatch test confirms an older journal fails readiness without losing admitted work. The cold startup tests verify recreation and competing initializers. A populated production upgrade, multi-region operation, broker behavior and administrative redrive are outside these measurements.
