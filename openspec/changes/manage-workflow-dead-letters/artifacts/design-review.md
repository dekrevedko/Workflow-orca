# Independent design review for delivery recovery

On 2026-12-19 two read-only reviewers examined the amended [subscription design](../../support-typed-event-subscriptions/design.md), its [recovery dependency](../design.md) and the canonical contracts on the execution-owner branch at `15b42f9e`. Each requested changes, rechecked the revised documents and approved the design for implementation. This review does not establish runtime correctness, provider conformance, external delivery guarantees or release readiness.

## Decisions after review

| Reviewer | Finding | Accepted correction |
|---|---|---|
| Delivery contracts | EV-001 still listed four routes. EV-021 required one exact contract and correlation on all waits. | Align the closed route list with EV-010. Distinguish an ordinary wait from a subscription occurrence. Show a definition-independent ingress example. |
| Delivery contracts | A later wait could inherit an earlier reply, or a timed-out repair could remain pending forever. | DU-082 captures the original candidate under the owner fence. PR-081 binds redelivery to that exact wait and requires cleanup even without a later wait. A shared subscription survives a single occurrence timeout. |
| Both reviewers | A replacement dispatcher or delayed old sender could invalidate an earlier safety decision. | Pin the authorized destination and check it again before every send. Require coverage of delayed sends or verified sender quiescence or fencing with proof of no effect. A negative lookup alone cannot authorize a resend. |
| Recovery contracts | The existing external pump can retain retryability indefinitely. | DU-083 introduces a finite, durable per-generation limit. Count settled adapter failures once across automatic and manual attempts. Preserve uncertainty and exclude failed claims. |
| Recovery contracts | A reply can have no instance owner, and a terminal race could leak space or create two episodes. | Resolve an unbound record under exact maintenance, delivery and route or intent revisions. Use one closure-only episode and release pending capacity once. Reject writes blind to generation. |

## Implementation order and evidence

First persist stable obligations and binding history with [subscription task 3.1](../../support-typed-event-subscriptions/tasks.md). Then follow the [operator and provider tasks](../tasks.md) and AC-665–670. Both engines need delivery isolation checks. Only Durable has persistent inspection and redrive. Exercise the provider races and broker redelivery before enabling any recovery actions.

The [previous review](../../support-typed-event-subscriptions/artifacts/design-review.md) identifies the original three-change package. This review supersedes its subscription and canonical digests only for the files amended here. The [synchronization record](sync-openspec-provenance-2026-12-19.md) covers nine additional rows. The [reversible fixture](../../../../tests/OrcaCore.DeveloperSurface.Guards/Fixtures/dead-letter-canonical.json) verifies each of the eleven amended canonical files against that prior package.

## Review inputs

Each change group contains the proposal, design, tasks and deltas. Hash each UTF-8 file with LF line endings using SHA-256. Sort rows by ordinal repository-relative path, using forward slashes. Each row contains path, tab, lowercase hash and LF. Hash the joined UTF-8 rows using SHA-256.

| Group | Files | SHA-256 |
|---|---:|---|
| support-typed-event-subscriptions | 8 | `ca37ccbf4fabf84856c208d002508aee1b2275c42f816665965480c424e15ad4` |
| manage-workflow-dead-letters | 7 | `b72ae6d886c975c1c80845e3b97bdb9ba232b5e6ebb74fb29a8bbabe9a2f2c2d` |
| Canonical amendments in this review | 11 | `27ffe846009b28a08faae48cdfb03dc011fefa9ff2ab67dce08ff6f3dcbd03cb` |
| Combined canonical package | 18 | `3bd11f6f7b4fd9337f5a70801409b2818d14eeea5d488387446e3e40f93b2796` |
