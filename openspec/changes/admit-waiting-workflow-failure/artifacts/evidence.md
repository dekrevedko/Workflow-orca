# How waiting workflows fail today

Measured on 1 January 2027 from `a77c9d85`. Its product source matches `1ae2fb34`. All changes were made in a disposable copy. The edits and probes are in [probes.diff.txt](probes.diff.txt) and the raw results in [observed.txt](observed.txt).

## Where failures start

**Ephemeral.** The [earlier inventory](../../centralize-internal-lifecycle-transitions/artifacts/ephemeral-writers/inventory.md#1-a-waiting-instance-can-fail-but-the-table-has-no-such-rule) recorded four failures from `Waiting`: two after a resumed step and two from a faulted continuation. Forcing failures through the current table left one probe unfinished and failed three existing cases.

**Durable.** Both failure handlers recorded the status they started from. The run covered 442 Durable engine tests, 776 InMemory certification tests and 212 hosting tests. All passed.

| Starting status | Failures |
|---|---:|
| `Running` | 46 |
| `Waiting` | 4 |
| `CancellationRequested` | 0 |

Three of the four were lease losses found in a waiting workflow by [lease reconciliation](../../../../src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.LeaseReconciliation.cs). The fourth was a rejected step. Its path was inferred from the code: the failure is published after its lease release is confirmed, through [settlement recovery](../../../../src/OrcaCore.Engine.Durable/Driver/DurableFiberDriverExecutor.LeaseFailure.cs). None of the instances was parked. The PostgreSQL, SQL Server and integration suites were not instrumented.

## Races from a waiting workflow

Each probe started from a stored `Waiting` status.

| Event before the failure is decided | Ephemeral | Durable |
|---|---|---|
| None | `Failed` | `Failed` |
| Deadline reached exactly | `TimedOut` | `TimedOut` |
| Deadline passed | `TimedOut` | `TimedOut` |
| Cancellation accepted | `Cancelled` | `Cancelled` |
| Terminated | Not probed | `Terminated` |

The Ephemeral probes used a faulted resource continuation. The Durable probes submitted a failure command directly, so they test the commit boundary and not a complete workflow. Both cancellations had finished by the time the Durable command arrived.

## Which failures end the instance

Each Ephemeral probe ran two branches and made one fail while its sibling was still blocked.

| What fails in a branch | Ephemeral | Durable |
|---|---|---|
| A step | Kept for the join. The instance stays `Waiting`. | By reading, kept for the join |
| The work that resumes it after a resource grant | The instance fails at once under both joins | By reading, backoff and then quarantine |
| An `If` condition | The instance fails at once under both joins | Kept for the join. The instance stays `Waiting`. |

With the sibling blocked on a resource, the failed resume went from a stored `Waiting` to `Failed`. With the sibling waiting for an event, and for every failed condition, the stored status was already `Running`.

On the root path, one fault was injected into the work that resumes an Ephemeral workflow:

| Blocked on | After the fault | End |
|---|---|---|
| `Delay` | `Waiting`, with no failure | Retried, then `Completed` |
| Event | `Failed` | `Failed` |
| Retry delay | `Failed` | `Failed` |
| Resource grant | `Failed` | `Failed` |

The Durable quarantine probe made every resume of a delayed root path fail. The third attempt parked the workflow with reason `Poison`, and it never failed.

A lost lease ends the whole instance by reading, including for a lease held by a branch. The [lease contract](../../../../docs/specs/17-selected-mode-capability-matrix.md) requires a terminal result there.

## Failure details in both engines

The same workflows ran through the public API of both engines. These pairs matched in status, code, message, authored location, occurrence and causes:

- A root step that throws as the first step, after a delay, on its last retry, with a blank message, or with text that contains line breaks and outer spaces
- A root step that returns a routing error, or a branch step that returns a lifecycle error
- A branch step and a `ForEach` item step under `WhenAll`
- Two failed branches and two failed items under `WhenAll`, including the order of causes
- A root condition, a branch condition under `WhenAll`, a `While` condition and an `End` projection

Only Ephemeral reported an exception type, and only for failed steps. These runs compare final results. They do not show that each failure started from `Waiting`.

### Other failures differ between the engines

| What fails | Ephemeral | Durable |
|---|---|---|
| A branch condition while its sibling is blocked | Ends the instance at once | Kept for the join |
| A wait correlation selector | `WF-DEFINITION-INVALID` with a longer message | `WF-STEP-UNHANDLED` with the original message |
| A branch `Return` projection | `WF-DEFINITION-INVALID` with a longer message | `WF-STEP-UNHANDLED` with the original message |
| A join merge | `SFE-MERGE-001` | `WF-STEP-UNHANDLED` with the same message |
| The function that creates a branch's starting state | `Failed` with the original message | Never fails. Quarantined as `Poison`, and the original message is lost. |
| A step that times out, at the root or in a branch | `WF-STEP-TIMEOUT`, with its own operation ID in the message | `WF-STEP-TIMEOUT`, with a different operation ID |
| A root step that returns a lifecycle error whose message contains `: ` | `WF-LEGACY-LIFECYCLE` with the whole message | `WF-STEP-UNHANDLED`, and the text before the colon is lost |
| A step message with a NUL character | Kept | Replaced with U+FFFD, as Durable already does for stored text |

Status, location and occurrence still matched in every step failure above. The timeout text and the NUL replacement are expected. The other rows need a separate decision. None of them depends on the proposed rule.

## What enforces each result

| Rule | Ephemeral | Durable |
|---|---|---|
| A due deadline wins | `Fail` compares the failure time with the deadline | The command processor refuses the commit, and the next drive times out |
| An accepted cancellation wins | `Fail` checks the cancellation flag | The expected stream version and the driver. The handler alone accepted a failure from `CancellationRequested`. |
| An elected failure stands | The instance is already terminal | By reading, the owner record accepts only `Failed` until that failure is published |
| A terminal status stays | `Fail` checks the status | The handlers return no events |

The Durable handler gap had no visible effect in these runs. Removing the Ephemeral cancellation check did not change that probe either, because the cancellation ran first. The proposal therefore asks for tests that drive the instance directly.

## Trial of the proposed rule

With the rule added and Ephemeral `Fail` routed through the table, all 757 Ephemeral and 44 Acceptance tests passed, and the four Ephemeral races gave the same results. An optional recorder in the probe copy made some parallel tests fail because they shared one output file. It was off for these totals. This trial shows that the rule is sufficient for those paths. It does not replace the review in lifecycle task 2.4.

## Not established

- A failure elected in Durable before a deadline, cancellation or termination was read and not probed.
- Durable without a stored owner record was not probed for that case.
- Failure details were not compared for `WhenAllOutcomes`. Other step failures may also differ in code or message.
- Lease loss in a branch was read and not probed.
- Cold replay of a failure from `Waiting` was not tested separately.
