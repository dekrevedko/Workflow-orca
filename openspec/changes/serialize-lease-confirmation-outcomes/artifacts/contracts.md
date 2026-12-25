# Proposed canonical contract amendments

Base `819ba150`. Proposed only. Add both [management](../specs/management-and-querying/spec.md) and [persistence](../specs/durable-persistence-and-outbox/spec.md) blocks with all scenarios verbatim under their canonical Requirements headings. Preserve earlier requirements. Apply the numbered additions together at task 1.2 after independent approval. Register the amendment and refresh the [source map](../../../../docs/normative-source-map.md). Check every mapped file, including observability, and renumber on collision before adoption. AC-699 and AC-700 are already assigned on master. Reserve space for Stage 2 reconciliation.

## [09 Management operations](../../../../docs/specs/09-requirements-management-operations.md)

### MG-086 Confirmed release and workflow visibility

A trusted confirmation SHALL preserve MG-064 precedence. A verified provider acceptance identifies the winner and releases the original tickets at most once. When execution ownership blocks workflow publication and durable repair is established, the winner SHALL receive `Released` and eligible replay SHALL receive `AlreadyConfirmed` without waiting for that owner to yield. A competing token bound to the supplied ID retains `ConfirmationConflict` precedence. Acknowledgement does not imply immediate checkpoint visibility. Uncertain acknowledgement permits safe retry using the same ID and token. Cancellation does not undo a committed release. No failed read or unproven acceptance can manufacture success.

## [06 Durable execution](../../../../docs/specs/06-requirements-durable-execution.md)

### DU-089 Confirmation repair follows execution authority

Fresh and retained confirmation receipts SHALL use one repair decision. Preserve the verified provider result across workflow version changes. On live owner contention with matching pending repair, stop inline publication without repeated conflict retries. Revalidate after a stale version or ownership transfer and recognize an already completed matching closure. Only the current fenced owner can publish under the expected workflow version. Stop elections retain priority. Recovery SHALL preserve terminal state, dependent admission rules and the original complete grant. Unresolved or inconsistent evidence prohibits speculative closure.

## [10 Provider model](../../../../docs/specs/10-provider-model-and-extensibility.md)

### PR-092 Confirmation receipt and pending repair

InMemory, PostgreSQL and SQL Server SHALL atomically persist the winning confirmation identity, disposition evidence, exact ticket release, eligible promotions and independently discoverable repair duty. Retain the evidence and duty until the matching owner-fenced workflow commit records the winning ID and clears only its token. Keep accepted evidence through the normal retention window. A volatile store guarantees recovery while its backing state survives. Both databases SHALL support discovery by another eligible host after process loss without caller replay. No new persistent representation or schema is required.

## [12 Acceptance criteria](../../../../docs/specs/12-acceptance-criteria.md)

- **AC-707** On each provider, hold the owner after quarantine through both confirming calls. Require `Released`, then `AlreadyConfirmed` before owner release. Race two IDs, two tokens, normal release and a lost response. Prove exactly one group release and original winner, no duplicate admission, correct MG-064 precedence and eventual fenced publication. Reject unverified acceptance and malformed ticket substitution. [MG-086, DU-089]
- **AC-708** Interrupt before provider acceptance and verify that recovery retains quarantine and occupied capacity until trusted confirmation arrives. Recovery must never supply that confirmation. Exercise caller retry with the same ID and token. Interrupt after acceptance on both sides of the workflow checkpoint commit, change owner and advance the workflow version. Require eligible recovery without another confirmation, preserved terminal outcome, matching retained evidence, no premature purge and an unaffected successor. Exercise cancellation, timeout and repeated repair on all three stores within their durability boundaries. [DU-089, PR-092]

## Unchanged surfaces

The existing results and diagnostics already describe both observations. No additional public declaration, observability dimension, control option, workflow data migration or release qualification claim is proposed. The existing owner rules in 16 and telemetry in 15 remain binding.
