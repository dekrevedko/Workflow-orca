## Why

Ten thousand jobs can overwhelm one database even when every workflow is correct. Operators need one simple budget across different steps, with no obligation to prove the outcome of a failed transaction before ordinary traffic can resume.

## What Changes

- Target v1. Compile a workflow annotation (A) and a named step default (B) into the same requirement. A host configures each resource once, without listing step types.
- Support host-local limits on Ephemeral and Durable, plus distributed limits on Durable. Offer concurrency, shared and per-lane rolling start rates, and an optional class ceiling within a shared budget.
- Couple distributed grants to physical dispatch activity. Park exact requests before author entry, free workers, wake eligible work on release or due time, and recover without host discovery or a separate permit heartbeat.
- Provide a narrow host policy interface for advanced allocation. Keep protected lexical leases, external evidence, exact-type throttles and transient pools independent. No silent conversion of existing definitions or quarantines.
- Require provider race tests, real-world samples per policy, migration guidance, operator diagnostics and endurance evidence before support claims.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `workflow-authoring`: one normalized step requirement across both declaration forms.
- `developer-facing-surface`: typed host configuration, validation and advanced policy contracts.
- `runtime-resource-governance`: concurrency, start accounting, class limits, fairness and policy composition.
- `durable-persistence-and-outbox`: transactional admission, recovery and durable wait identity.
- `durable-runtime`: execution-linked capacity, parked visits, control races and signalling.
- `quality-and-verification`: executable examples, cross-provider proof and release gates.

## Impact

Stage 2 planning uses local integration `d2affd49`, combining [PR #143 at 739d9585](https://github.com/dekrevedko/Workflow-orca/commit/739d9585c5148815c8e68d51fb933fbb07a4005a) with Stage 1 recovery controls. The original prototype used `045b4caa`. The integrated tree supplies keyed storage, execution authority, protected settlement and scheduler hints. Ordinary admission still needs an atomic provider decision and recoverable waiting.

This affects authoring, compilation, both engines, Durable hosting, protocol, providers, certification, examples and operator guidance. **BREAKING** for workers or stores that cannot interpret newly enabled definitions and schema. Fence mixed versions before activation. Existing unbound definitions retain their semantics and fingerprints. Extend the closed host compatibility failure hierarchy under [§17](../../../docs/specs/17-selected-mode-capability-matrix.md) only after review. Preserve registration result variants and check exhaustive consumer matches.

[Design](design.md) · [Policy examples](artifacts/examples.md) · [Qualification](artifacts/qualification.md). [Managed integration](../add-managed-resource-integration/proposal.md) and [resource-aware scheduling](../plan-resource-aware-scheduling/proposal.md) are independent future decisions. Neither blocks v1.

The [provider handoff](artifacts/provider-integration.md) records the atomic admission experiment, the agreed stop rule, integration with keyed storage and the evidence boundary for #77. This is a proposed contract. Canonical synchronization, independent review and implementation approval remain pending.
