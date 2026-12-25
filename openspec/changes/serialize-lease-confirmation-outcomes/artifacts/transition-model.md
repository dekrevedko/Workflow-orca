# Should we adopt a state-machine library?

**Recommendation** — use a small typed decision for confirmation. Keep the existing [Core lifecycle table](../../../../src/OrcaCore.Core/Lifecycle/LifecycleMachine.cs) and the [Ephemeral adapter](../../../../src/OrcaCore.Engine.Ephemeral/Execution/WorkflowLifecycleTransition.cs). Avoid a new dependency in this change.

## What actually gets simpler

Today the recovery method handles the provider decision, receipt replay, matching, checkpoint publication and retry classification in the same loop. The fresh and retained paths make similar decisions independently. Extract one decision over verified facts. Callers can ask whether a transition is allowed by evaluating it without side effects. Use the returned decision once and check the durable preconditions again at commit.

| Question | Suggested representation |
|---|---|
| Can this lifecycle trigger run? | Existing immutable map keyed by status and trigger. A single lookup supplies the next status or a rejection. |
| Who won confirmation? | Provider result and accepted binding. Preserve whether this invocation won. |
| May a worker close the workflow obligation? | Validate the complete original grant, current authority, expected version and receipt. |
| Can publication wait? | A typed busy or control outcome with verified pending repair. Otherwise reload, recognize completed repair or preserve the error. |

A try-style lookup on the existing table would avoid constructing an exception for an expected refusal. Use it only where callers need that API. A preview can go stale even if it was valid when read.

## Small comparison

An isolated .NET 10 Release console program used the 16 existing Core transitions and a six-edge confirmation model. The smaller graph allowed newer-head reload and verified receipt acceptance from quarantine, owner contention, replay and checkpoint completion from pending repair, and replay from released. Trigger inputs in this graph already represent checked facts. None of the implementations can prove those facts by inspecting a trigger name.

| Matrix | Allowed | Rejected | Result |
|---|---:|---:|---|
| 9 workflow states × 10 triggers | 16 | 74 | All implementations agreed |
| 3 confirmation states × 5 triggers | 6 | 9 | All implementations agreed |

A direct enum switch, an Ephemeral-style frozen lookup and [Stateless 5.21.0](https://www.nuget.org/packages/Stateless/5.21.0) gave identical permission and next-state results. The generated switch and table used one rule per edge. Stateless consumed the same edge list, plus an external state accessor, a setter, reentry handling and a check before firing. It did not reduce the number of domain rules.

In the small confirmation loop the switch and table allocated zero bytes per transition attempt. The configured Stateless instance averaged about 261 bytes for `CanFire` and 699 bytes for `CanFire` followed by `Fire` when allowed. These are local measurements over all 15 pairs, 4,000 repetitions per sample, one warmup and five measured samples. The machine was reused serially, setup excluded, tiered compilation disabled. The comparison excluded storage, async I/O, production guards, logging and provider transactions. It is not an end-to-end performance claim.

[Stateless](https://github.com/dotnet-state-machine/stateless) offers useful hierarchical states, inspection and diagram generation. Its single-threaded execution model still needs serialized access and its guards should be side-effect free. Those properties suit a host-local lifecycle when hierarchical transitions become costly to maintain. Here the existing static map is already inspectable and can generate diagrams directly.

## Decision boundary

Keep provider evidence, execution authority and workflow publication separate. A single `Released` flag would erase the interval in which the provider has durably released capacity but the checkpoint remains quarantined. A large combined state graph would multiply cases for cancellation, deadlines, owner changes and recovery. Model only the decisions that remove duplication. No generic FSM framework, mutable per-workflow machine, stored machine version, new worker or hidden entry action is needed.
