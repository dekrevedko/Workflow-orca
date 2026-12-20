## 1. Establish compatibility evidence

- [ ] 1.1 Check the reviewed CR-080, DU-080, PR-080, document 17 and AC-654–656 contract baseline. Record pre-change failures for same-inventory role swaps (#82, #124) including terminal state reopen and same-shape DTOs.
- [ ] 1.2 Pin expected manifest bytes and mismatch paths for reflection and generated metadata, root/branch/item-only values, renamed fields, no output, signal-only waits and typed dynamic events. Add an intentional collision control.

## 2. Build and register contracts

- [ ] 2.1 Produce canonical schema records and role-labelled manifests in the shared compiler with separate structural fingerprint and stable wire identities.
- [ ] 2.2 Add explicit reader/writer registration, atomic local batch comparison, typed conflict diagnostics and exact handle/reference checks across Ephemeral and Durable. Verify no partial install or service startup on conflict.
- [ ] 2.3 Bind dynamic wait proof and static event schema declarations, including nested publishes. Verify failed registration, same-name incompatible events and malformed/unproven reads leave state and inbox intact.
- [ ] 2.4 Bind normalized envelopes, idempotent starts and pending intents to the wire and input schemas. Test equal byte sequences with distinct declared shapes and identity-first conflict.

## 3. Bind durable storage

- [ ] 3.1 Implement atomic catalog compare/install and incarnation invalidation in the provider contract and InMemory store. Reject incomplete providers at startup.
- [ ] 3.2 Implement PostgreSQL schema and concurrent catalog transactions, including aborted batches, lost acknowledgement, two starting hosts and restore.
- [ ] 3.3 Implement the equivalent SQL Server contract and contention tests without changing support status.
- [ ] 3.4 Verify binding before DAG input/child start, lazy activation, initial decode, restart, rollover, and terminal state/output reads. Test former and incompatible readers.

## 4. Qualify

- [ ] 4.1 Run AC-654–656, existing owner, static/dynamic resume and field-loss suites, clean package and generated/AOT fixtures. Preserve #83 and #114 controls.
- [ ] 4.2 Record storage growth, startup cost, drain, writer fencing and restore/rollback rehearsal. Obtain independent implementation review for both engines and provider behavior before enabling dependent work.
