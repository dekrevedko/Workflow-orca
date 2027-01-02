# Proposed contract amendments

Pending against `a77c9d85`. The [pending inventory](pending-openspec-provenance-2027-01-01.md) adds one requirement. No existing heading or capability purpose changes. CR-083 and AC-713 are unused on master, in PR 161 and in the local persistence proposals. Check them again before adoption.

## Runtime

Append [An elected failure can end a waiting workflow](../specs/state-driven-runtime/spec.md) with all nine scenarios to [state-driven-runtime](../../../specs/state-driven-runtime/spec.md).

Proposed text for [Document 04](../../../../docs/specs/04-requirements-core-runtime.md) follows.

### CR-083 Failure while waiting

The transition table SHALL permit `Waiting` with `Fail` to reach `Failed` for a failure that ends the instance. Existing join, retry, quarantine and lease rules SHALL decide which failures do, and SHALL apply before this transition. The failure SHALL first win the CR-030 election. A workflow deadline that is due, a termination or an accepted cancellation elected before the failure SHALL win, including when an engine still stores `Waiting`. A failure elected earlier SHALL stand. `CancellationRequested` and the terminal statuses SHALL have no `Fail` transition. An elected failure SHALL NOT be discarded while the instance remains nonterminal. Preserve failure details under CR-014 and CR-014a, lease release evidence and parking. When the same step failure, after policy exhaustion, ends equivalent workflows in both modes, the final status, authored location and occurrence SHALL match. This transition SHALL NOT change the code, message or other details that either mode already reports.

## Verification

Proposed text for [Document 12](../../../../docs/specs/12-acceptance-criteria.md) follows.

- **AC-713** Verify CR-083 from a waiting instance in Ephemeral and Durable. Cover Ephemeral work that fails after a resource grant, a retry delay and an event, a durable failure published after confirmed lease release, and a lost lease. Cover faults that other rules keep alive: an uncommitted Ephemeral `Delay` continuation, a Durable resume fault that reaches quarantine, and a failed step that waits for its join. Compare the status, authored location and occurrence of root, branch and item step failures across both engines, and show that each engine's code and message are unchanged. Cover a deadline before, at and after the decision, a late failure after another final outcome whose deadline has also passed, accepted cancellation, termination, a failure elected before each control, and every terminal status. Verify code, message, authored location, occurrence and terminal time, a single terminal record, and parked workflows. Record the stored status at each decision so that a case from `Running` is not counted. Include a negative control for each check. Prove no extra store operation or step call.

## Proposed [source map](../../../../docs/normative-source-map.md) entry

| Capability | Proposed owner | Existing boundaries | Evidence |
|---|---|---|---|
| state-driven-runtime | CR-083 in 04 | CR-014, CR-014a, CR-030, CR-031 and CR-082 | AC-713, tasks 2.1 through 3.2 |

## Why an amendment is needed

- CR-014 requires a step that fails after its policy is exhausted to end the instance as `Failed`. It makes no exception for a waiting instance.
- The [failure requirement](../../../specs/state-driven-runtime/spec.md) requires explicit failure transitions with error details. It also covers Ephemeral resume work that fails, where no step may have failed.
- CR-030 requires every transition to be declared. This one is not.

## Retained requirements

CR-030's order, CR-031's terminal behavior, CR-082's separation of query and authority, and the [lifecycle contract](../../centralize-internal-lifecycle-transitions/artifacts/contracts.md) stay as written. That contract still adds no transition. This change adds exactly one.

No public API, assembly friendship, persisted format, schema or store operation changes.

After approval, adopt the numbered entries, map, requirement and post-gate registry atomically under [task 1.2](../tasks.md).
