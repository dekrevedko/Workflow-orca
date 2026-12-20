## 1. Design and contract review

- [ ] 1.1 Review the evidence, existing requirements and decisions A–C with the maintainer. Obtain explicit design approval before proceeding. All implementation tasks remain blocked.
- [ ] 1.2 After design approval, inventory every admission, business entry, scope exit, stop, recovery, observation and child publication path. Specify the accepted sources of rollback and cleanup evidence, unknown outcomes and any public compatibility consequences. Resolve the pending-failure repair path and pin the provider representation and mixed-version policy.
- [ ] 1.3 Prepare and independently review the precise contract amendments to CR-014a/018/019, DU-056/060, DR-014/015/038, MG-062–065, composition, provider, observability and acceptance requirements. Preserve predecessor records and distinguish existing obligations from new guarantees.
- [ ] 1.4 After contract approval synchronize `durable-persistence-and-outbox` (1), `durable-runtime` (3) and `quality-and-verification` (1). Reconcile canonical and numbered documents, traceability and provenance through the reviewed amendment process. Revalidate the full corpus.
- [ ] 1.5 Obtain separate authorization for implementation against that exact reviewed contract and evidence plan. Strict validation and the pending record do not authorize implementation.

## 2. Establish distinguishing tests after authorization

- [ ] 2.1 Preserve the existing #128 and #138 controls. Reproduce #139 with a blocked governance writer and #77 with deterministic placement, ordinary and delayed retries. Record intermediate versions, exact identities and expected failures before changing runtime behavior.
- [ ] 2.2 Extend the bounded lease model with clean retry election, worker handoff, non-entry, surviving effects and two-commit settlement. Require counterexamples for unsafe variants. Separate model results from native evidence.
- [ ] 2.3 Exercise the composition matrix in the verification plan, including child notices, sibling independence, both join policies, cancellation winners, lost acknowledgements, restart and receipt mismatch.

## 3. Implement only after the review gates

- [ ] 3.1 Preserve durable retry evidence and compatible admission checks across supported providers. Verify worker-independent certainty, no physical overlap and stable operation identity.
- [ ] 3.2 Apply exact disposition to all exits, including structural failure. Preserve the elected outcome, recovery wake, bounded repair path and controls. Verify interruption and stale-owner schedules at each write.
- [ ] 3.3 Gate protected outcome consumption and the child terminal commit. Preserve existing DAG, ephemeral and public behavior outside the approved changes.
- [ ] 3.4 Run provider and integration checks plus the original bounded two-host invoice and unattended 64-posting cases. Record any unresolved behavior against its issue. Document the operational and compatibility consequences. Seek separate review before integration.

## 4. Release candidate only

- [ ] 4.1 During RC qualification only, run the 12-hour campaigns against the exact candidate packages. Preserve correctness, restore and drain requirements. Keep throughput, p95 and restore duration advisory. No endurance run is part of this design or pre-RC verification.
