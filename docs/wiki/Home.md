# OrcaCore wiki

**Start a workflow → coordinate work → operate the host**

Choose a path by what your application needs to survive. The examples run from a source checkout with the [.NET SDK selected by the repo](../../global.json). To consume published packages, follow the [installation guide](../packages.md#install-in-another-project). RC1 is published as a prerelease; stable 1.0.0 is pending.

| I want to… | Start here | Check your result |
| --- | --- | --- |
| Limit database traffic | [Execution resource limits](../developers/execution-resources.md) | [Reconcile the packaged jobs](../../eng/qualification/ExecutionResources/README.md) |
| Investigate a stalled limit | [Operator runbook](../developers/execution-resource-operations.md) | Reconcile work, waits and receipts |
| Run a workflow inside an application | [First workflow](../developers/README.md) | Input `41` becomes `42` |
| Book a clinic appointment | [Enterprise and small-business jobs](../developers/real-world.md) | One transaction fills the slot and updates the waiting list |
| Coordinate parallel work | [Structured execution](../developers/examples.md#structured-execution) | The fan-out preserves input order and returns `[30, 10, 20]` |
| Connect typed workflows in a graph | [Two-node DAG](../developers/examples.md#durable-dag) | The dependent node returns `42` |
| Persist work across worker restarts | [Durable worker guide](../developers/durable.md) | First run the approval example, then configure a persistent provider |
| Track down a stuck wait or duplicate delivery | [Troubleshooting](Troubleshooting.md) | Identify the instance, owner and committed outcome |
| Review the evidence for a deployment | [Verification guide](Verification.md) | Match the claim to the tested platform, revision and limits |

## Choose a deployment

- **Ephemeral** keeps work in the host process. Plan for [shutdown and dependency lifetime](../ephemeral-engine-developer-guide.md#shutdown-drain-recipes).
- **Durable** persists workflow progress. PostgreSQL 17 is the initial 1.0 target. Keep database-backed recovery testing separate from the in-memory examples. [Storage tiers](../production-readiness.md#durable-storage-support)
- **Typed DAG** adds dependency tracking to a durable host. Use it when nodes need independent workflow identities and observable results. [DAG observer limits](../production-readiness.md#dag-observer-envelope)

## Follow the release

See the [published package record](../github-publishing-status.md), [RC1 qualification](../releases/1.0.0-rc.1/README.md) and [1.0 acceptance checklist](../v1-acceptance-checklist.md). This file is a source draft for the wiki; it does not publish or synchronize the remote wiki. For behavior at a particular release, use that tag's documentation.

[Documentation map](../README.md) · [Examples](../developers/examples.md) · [Troubleshooting](Troubleshooting.md) · [Verification](Verification.md)
