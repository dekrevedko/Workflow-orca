# Design

## Context

[Proposal](proposal.md) · [Evidence](artifacts/evidence.md) · [Proposed contracts](artifacts/contracts.md)

A workflow reaches `Failed` from `Waiting` in four known ways:

| Path | Why the status is `Waiting` |
|---|---|
| Ephemeral: a step fails after a delayed retry or a resource grant | The stored status was not refreshed when the step resumed |
| Ephemeral: the retry or grant continuation itself faults | Every fiber can still be blocked |
| Durable: a step failure waits for its lease to be released | The failed fiber is blocked on settlement, by design |
| Durable: a waiting workflow has lost a lease it must hold | The loss is found while nothing is runnable |

Fixing the stale Ephemeral status would remove only the first row. The requirement does not name that row, so it stays correct after the fix.

## Goals / Non-Goals

**Goals:** give these failures one declared rule. Keep every existing winner, failure detail and terminal guarantee.

**Non-goals:** change which failures end the instance, change the election order, fix the stale public status, change lease settlement, or route any engine through the table.

## Decisions

### 1. Declare the transition

Add `Waiting` with `Fail` to `Failed`, using the existing reason `Failed`.

| Alternative | Why not |
|---|---|
| Set the status to `Running` first, then fail | It records a `Running` status that never happened and changes its timestamp. Durable would need an extra event. |
| Only fix the stale status | The other three paths remain. |
| Leave `Fail` outside the table | Two places would keep deciding when a workflow may fail, which CR-082 is meant to end. This stays as the fallback until approval. |

### 2. Existing rules decide which failures end the instance

The rule applies after that decision. It does not widen it.

| Fault | Existing owner of the decision |
|---|---|
| A step in a branch or item | CR-014 keeps it for the join |
| An Ephemeral `Delay` cannot resume and nothing was committed | [Timer retry](../../specs/ephemeral-continuation-ownership/spec.md) keeps it retryable |
| Durable cannot resume because of a store, replay or interpreter fault | DR-036 backs off and then quarantines |
| A committed lease ticket is missing | The lease contract ends the instance |
| Ephemeral work fails after a resource grant, a retry delay or an event | The engine ends the instance today |

The requirement names none of these cases, because restating them risks contradicting their owners. One general scenario says that the owning rule applies.

The engines do not treat every authored failure alike. The [evidence](artifacts/evidence.md#other-failures-differ-between-the-engines) lists the known differences. Lifecycle tasks 2.4 and 2.5 must keep the current behavior until they are decided.

### 3. The table does not choose the winner

The rule says what a winning failure does. It does not make a failure win. The order in CR-030 is unchanged, and equality with the deadline counts as due:

1. An outcome that was already elected
2. The workflow deadline
3. Termination
4. An accepted cancellation
5. A due step deadline
6. The result, including a failure

Ephemeral needs care here. An accepted cancellation is a separate flag, and the stored status can remain `Waiting` or `Running`. A caller that consulted only the table could therefore fail a workflow whose cancellation was accepted. The existing deadline and cancellation checks in `WorkflowInstance.Fail` must run before the table is consulted. This risk already exists for `Running`.

### 4. Refusals keep their meaning

`CancellationRequested` has no `Fail` rule. Durable relies on the driver and the expected stream version to enforce this today, because its failure handlers reject only terminal instances. Lifecycle task 2.5 should make the handler refuse too.

`HandleBackgroundResumeFailure` catches a lifecycle exception because another outcome may have won. That is correct only when one has. A refused failure on a workflow with no other outcome must not be swallowed.

Durable parking also shows as `Waiting`. The driver returns before running a parked workflow, so this rule gives it no new way to fail.

### 5. Equal outcomes, not equal storage

When the same step failure ends the workflow, both engines must agree on the final status, authored location and occurrence. This change must also leave each engine's code and message as they are. It does not promise that they are equal, because a timeout message contains an operation ID that each engine builds differently, and a few other cases differ today. The promise stops at step failures because selectors, merges and branch states differ more. The engines also keep different records. Durable must not store exception types or live exceptions, and the comparison leaves those out. Durable also replaces text that it cannot store, such as a NUL character.

## Risks / Trade-offs

- **The new rule hides a wrong failure.** Each race below needs a test that fails when its check is removed.
- **A test passes without using the rule.** Releasing other waits can set the stored Ephemeral status to `Running` just before the failure is applied, while the public status still says `Waiting`. Tests must record the stored status at the decision.
- **A later caller skips the election.** Decision 3 requires the checks to run first, and the tests drive the instance directly.
- **The engines drift apart.** One table of cases runs against both.

## Migration Plan

1. Approve and synchronize the contract.
2. Add the rule and its tests. Nothing calls it yet.
3. Lifecycle task 2.4 routes the Ephemeral call.
4. After PR 161, lifecycle task 2.5 aligns Durable and this change runs the shared cases.

Before step 3, reverting means removing one declaration. No stored data changes at any step.

## Open Questions

None that block approval. Durable without a stored owner record was not tested with a failure elected before a cancellation. Task 3.1 covers it.
