## 1. Review and contract adoption

- [x] 1.1 Independently review the exact proposal, measurements, design, delta, AC-697 mapping, evidence and pending provenance. Resolve findings and checkpoint the reviewed planning changes before synchronization.
- [x] 1.2 After explicit approval, coordinate the pending `quality-and-verification` (2) inventory with [SQL Server task 1.2](../optimize-sqlserver-workflow-storage/tasks.md). Synchronize the approved PostgreSQL addition (1), AC-697, traceability, registry and proven historical guard transition. If both are approved, synchronize both together. Otherwise rebind the remaining open operation to its owning task and refreeze the actual count. Check the entire crosswalk including every capability, mapped file and explicit Document 11 exclusion. Record the exact synchronization diff and approval evidence. Validate, independently review and checkpoint the synchronized contracts before any product work.

## 2. Establish the comparison

- [x] 2.1 Pin the baseline and matched PostgreSQL profiles, payloads, statement and trip instrumentation, negative controls, plan captures and quantitative adoption rule described in the design. Reproduce the real start, append and eligible-claim paths before prototyping.
- [x] 2.2 Add real-session controls for duplicate and conflicting keys, missing bindings, rotation, rollback, lost acknowledgement, takeover, cancellation and clock rollback. Verify Durable and DAG invariants after reopen. Review and checkpoint.

## 3. Compare write candidates

- [x] 3.1 Map result dependencies and prove the existing cross-path lock order against stock writers for same-key starts, pending intents, inbox routes, membership changes and DAG identity races. Trial bounded independent writes inside existing transactions. Verify all row counts, failures, cancellation boundaries and pool reuse.
- [x] 3.2 Check the live exclusion arbiter and exact input identity. Compare a prepared, conditional new-start subset only where legal. Retain ordered fallback for other paths. Measure fenced appends separately and reject any loss of required authority evidence. Review and checkpoint.

## 4. Compare discovery and qualify

- [x] 4.1 Compare existing, ordered prefix and complete native fallback queries under varied skew, active cardinality and plan reuse. Check typed filters, excluded siblings, timed eligibility, empty reads and stable tie order against a reference.
- [x] 4.2 Exercise concurrent mixed, direct and grouped selectors, the locked A/B prefix with later C ahead of B extras, untagged heads, partial release, generation changes, extras, recovery and trigger-independent wakes. Prove progress, revalidation and no persistent late work after stop. Review and checkpoint.
- [ ] 4.3 Publish matched evidence for each candidate and combination with all failures. Run provider, Durable, DAG, installation, recovery and cross-provider controls. Retain only independently reviewed qualifying candidates. Document rejection, PR-080/084 overlap or drain and fence evidence, rollback and operator implications, then checkpoint and close the change after final review.
