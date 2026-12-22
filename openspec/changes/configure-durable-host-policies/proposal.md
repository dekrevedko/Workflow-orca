## Why

Operators cannot configure the five-minute continuation and timer leases in [#126](https://github.com/dekrevedko/Workflow-orca/issues/126). Some internal settings pass validation but never reach the driver, and the written segment default diverges from the shipped one. The [grouping proposal](../bound-durable-continuation-grouping/proposal.md) limits concurrent work and record exposure but leaves recovery timing and failure policy unresolved.

## What Changes

- Add an optional typed `OperatingPolicy` to `DurableEngineHostOptions`. Keep the four proposed grouping settings in their original location. One immutable profile governs all consumers and duplicate registration checks.
- Make all 18 existing hosted-service values actionable through the combined proposals. Expose 17 here, with worker concurrency owned by grouping. Include the previously hard-coded expired-owner scan cadence within its safety ceiling.
- Route effective limits through hosted reads, runtime visits, retry decisions, drain and operational statistics. Keep the same defaults. Correct the 256-command reference to 64 and retain stricter fairness bounds.
- Consolidate duplicate defaults by meaning. Keep protocol, identity, fencing and storage constants outside public operator configuration. Document every option, range, owner, tuning consequence and upgrade rule.
- **BREAKING** for conflicting duplicate registrations that currently differ only in `WorkflowEventFailureLimit` and pass silently. Enforce the existing identical-profile rule. Existing valid single registrations require no changes.

## Capabilities

### New Capabilities

None.

### Modified Capabilities

- `developer-facing-surface`: typed policy, validation, immutable registration and compatibility.
- `durable-runtime`: scheduling, recovery, drain, segment budgets and failure accounting.
- `durable-persistence-and-outbox`: propagation and effective lifetime of claim settings.
- `management-and-querying`: operational observations under the configured threshold.

## Impact

Based on `b3e98dbd`. Affects Durable hosting, driver construction, first-party providers, API fixtures, operational guidance and tests. No new provider methods, schema, package, role, event kind, automatic configuration binding or live reload. No change to workflow definitions, lease-protection evidence, Ephemeral behavior or DAG turn authority.

See the [inventory](artifacts/inventory.md), [operator reference](artifacts/configuration.md), [numbered amendments](artifacts/contract.md) and [verification plan](artifacts/verification.md). See the [joint synchronization record](artifacts/sync-openspec-provenance-2026-12-21.md) for adoption alongside [bounded grouping](../bound-durable-continuation-grouping/artifacts/contract.md). Runtime implementation and qualification are separate.
