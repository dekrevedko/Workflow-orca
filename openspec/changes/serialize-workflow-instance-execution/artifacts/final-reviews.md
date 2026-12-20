# Independent reviews and qualification evidence

## Durable production review through 997002e1

**APPROVE** for the functional production delta from `417877ba` through `997002e1bdb9c92e6a2d1071fb0b681b48b12868` in the scoped review below. The reviewer authored the process matrix and the later test adaptations. Those fixtures are reported as qualification work and excluded from this independent approval. This verdict does not authorize a release.

* In `9fe83148` all three provider append paths capture the batch before waiting, check the target instance across the workflow write set and validate the existing inbox identity before applying a state-only change. A correlation record without a bound instance requires a matching target. PostgreSQL archive samples time after its maintenance locks. SQL Server locks authority before the state document. Successful archive preserves the authority floor and purge retains the tombstone.
* In `DurableScopedReservationRecovery`, discovery alone cannot close a reservation. The sweep takes the key, reloads the checkpoint under the grant, verifies position, and reconciles the holder and token against durable release evidence. The workflow-side append uses the current owner and version. Discovery progresses to unrelated keys after a candidate error. A live promotion still requires the pending occurrence and matching reservation before the ordinary acquisition command.
* In `6bfde190` promotion stops at an ineligible FIFO head. A rejected control or deadline check retains a wake so its reader can withdraw the occurrence. In `997002e1` protected releases require the matching instance's grant and reach the provider's execution fence. Scoped receipts survive holder-key reuse. Purge requires the irreversible retired authority for the same partition. The process matrix observed a stale protected release fail at an unchanged workflow version while preserving the ticket.
* At `997002e1` the direct advanced `IWorkflowProjectionStore.ApplyAsync` port could still replace a managed projection without a conditional append. This finding was closed in the follow-up review below.

## R04 and R06 qualification

The combined candidate exposed an ordering difference. Both relational stores reject an expired owner before checking the competing stream version. InMemory checks the earlier version or inbox predicate first. The real losing callers now retain their respective rejection and cancellation assertions. A replay with fresh authority isolates the original version or inbox conflict. A second probe keeps the stream current and the expired grant unchanged. R06 still requires the failed contender to reload the independent checkpoint, preserve its sentinel and use the winning confirmation ID. The R04 deadline schedule additionally isolates the poisoned inbox state with a current version.

The complete `ResourceWakeTests`, `ResourceConfirmationTests` and `ResourceConfirmationLiveTests` classes ran serially in the xUnit v3 runner with `-parallel none`. InMemory and PostgreSQL ran on `997002e1` and SQL Server on `14bf9284` with the same product sources and test edits. All runs used SDK 10.0.403 and independent artifacts under `C:\codex_scratch\workflow-orca\owner-process`.

| Store | R04 | R06 protocol | R06 live | Runner XML SHA-256 |
|---|---:|---:|---:|---|
| InMemory | 4/4 | 8/8 | 1/1 | `9082b60b012e3d0b2f2948d285f27c1eddfdc9b65579835bb42c13667968cf28` |
| PostgreSQL | 4/4 | 8/8 | 1/1 | `1ae6235966a24ba45566a7b792d272786b5a8265d416ebe8b2c9d50d6370deac` |
| SQL Server | 4/4 | 8/8 | 1/1 | `f19eb9735bc1251f16b283a634de761783eeec53827f2e92ee5dbabdd3725506` |

The five mutation functions in `scripts/verification/test_resource_wake_controls.py` and the `BypassNativeExpectedW` function in `test_resource_confirmation_controls.py` were applied individually to scratch copies. Each isolated MSBuild substitution produced its named failure and expected oracle stack frame in the InMemory test. The intact classes passed 13/13 before and after. This checks the current assertions without rewriting historical source pins or claiming a rerun of the pinned qualification harness. The individual results and mutant hashes are in `controls/results.json`.

## P05 qualification

Two simultaneous live append proposals for one workflow are now excluded. The race starts the sweep first, observes its live grant and refuses an independent take. A controlled expiry leaves that proposal pending at the provider while the current hint acquires a new epoch on another service root. A stale release fails before the hint commits. Forwarding the original losing proposal fails on authority. Replaying it under the still-held successor isolates the version check. Both providers reported epochs 7 and 8 with expected version 22 and actual version 24. The case retains the original occurrence, distinct proposed continuations, duplicate suppression and invocation count checks.

Both `PromotionRecoveryTests` classes passed 2/2 serially with xUnit v3 on product `fdffcdb7df6bb46665d7ba1067b13d0118bd3f4d` and `PromotionRecoveryCertification.Race.cs` blob `accd7f2b3dab8e08278c6da20965b6d65c8989e6`. XML SHA-256 values were `522f56c65caa03abd3e17d1158fc2c3146c5eea75d75783538de8f5a6116a036` for PostgreSQL and `a879f8febc67475ef5e60b1db6b4a3445e3f02b460b6cf25edf5fecd45668c69` for SQL Server. Historical qualification pins were left intact.

## Provider follow-up through 99eed4b0

**APPROVE** for the functional delta in `src` from `997002e1` through `99eed4b0d6dd7d18037bfab81bddb4bf62a91e60`, including the matching restoration SQL. This review excludes its author's regression tests.

* In `fdffcdb7` all three stores capture projection imports and check each distinct target before mutation. Nested summary targets must agree. An activated or purged instance rejects standalone import. Relational providers acquire sorted authority locks before projection writes. PostgreSQL wait removal matches the instance and wait ID, and upsert cannot reassign a foreign wait. A foreign upsert aborts the transaction, including any previous checkpoint write. The historical operational repair fixture now edits its own isolated test database directly.
* The first fix initialized empty rows for projection imports. A governance conflict on an unknown workflow could still commit a lock row with a null payload when the workflow check short-circuited fence validation. Offline incarnation rotation rejects a missing identity. In `99eed4b0`, initialization runs inside the common relational lock while the transaction holds the row. A new inert row stores both identities and has no grant or scheduled recovery. The rotation script excludes epoch zero from rediscovery. The PostgreSQL before-commit hook now runs after the authority update in the same transaction.
* The `InstanceOwnership` source review covers a bounded PostgreSQL workload and an isolated rehearsal. The workload compares boot and epoch per held key across the pressure interval, checks individual renewal deltas and all idle rows, and requests cancellation through the opposite host. The restoration drill uses separate role credentials, verifies exclusion in both directions and reads completed and waiting workflows on a restarted source before draining again. Its rollback boundary precedes successor admission. The cold sample measures an orderly restart plus explicit wake. Physical step-entry timestamps cannot determine when admission occurred. Unpaced invoice and worker-loss qualification require separate evidence on identical package bytes.

## Missing workflow and DAG clock qualification

`RejectedUnknownWorkflowPreservesRestorableIdentity` submits missing journal-head and missing checkpoint proposals through each relational governance provider. Both must conflict at version zero with no aggregate advancement. A separate connection then reads both native rows and verifies initialized store and instance identities, epoch zero, no grant and no recovery timestamp. Replacing just `RelationalInstanceAuthority.cs` with the version from `fdffcdb7` in a scratch PostgreSQL build failed at the null-payload assertion as intended. The failing XML SHA-256 was `0f77d3ab05818d4ba4765f49244399bcfcf81d600ece4fb16146e0f884c905d8`.

`DagObservers_RecipientReplacementRejectsLateOldCleanup` previously advanced the observer's transaction time while the outbox claim used native wall time. The certification now supplies that same controlled instant to the claim store. It still checks the live registration after unsubscribe, the ten-second lease before and after an eleven-second advance, recipient replacement, stale dispositions and child-start preservation.

The serial xUnit runs used product `99eed4b0`, the unknown-workflow test sources in `bac219f7` and DAG fixture blob `5e5142c5a0c34c117bd4a8d500fa5821c0b0ccca`. PostgreSQL ran on `99eed4b0` with the tests overlaid. SQL Server and InMemory ran on `bac219f7` with the same product and case sources.

| Store | Passed | Runner XML SHA-256 |
|---|---:|---|
| PostgreSQL | 2/2 | `ca590d39882e6e3291fa9f920718f7933200461dbe64c55dd3bff3b966824157` |
| SQL Server | 2/2 | `0961a308281ea40e9c805eb9b17da9d06d3479c81355cfa0c0561bcaa9c00148` |
| InMemory, DAG only | 1/1 | `e24fd1f30b2f0bcd81bb587d089bf76c02e8bb13261bdc6f81ae865e0a013021` |

## D02 handoff qualification

`DurableHandoff_IndependentOwners` still runs both the failure before match application and the lost response after match application. For the latter, the original losing request sees a superseded grant on SQL Server before the state document is consulted. PostgreSQL and InMemory observe the stale route first. Independent native append probes now isolate the expired grant at the current stream version, the stale route under fresh authority at the current version, and the old stream version under fresh authority without a route mutation. History length, winning and losing continuation identities, inbox state, pending resume and recovery checks remain in place.

All six cases passed serially on `bac219f7` with fixture blobs `d6df4caedd900edd5155ee8e4dba0efb4baed3fb` and `8fe4d5236cf28d346ae698c8686361d3a671c219`.

| Store | Passed | Runner XML SHA-256 |
|---|---:|---|
| PostgreSQL | 2/2 | `a31e3eb3e441feca8e8fb5097e134ad9b23c25fe43e802db18cbd5e40fa48121` |
| SQL Server | 2/2 | `e05d4e73b4781fe4079490ba2f686c06058a19fa158843463a51c6e462e9137f` |
| InMemory | 2/2 | `37a93ec8a2328b9e679c0c62069d73cbbe7317e0e746b761b0752a271e8f3798` |
