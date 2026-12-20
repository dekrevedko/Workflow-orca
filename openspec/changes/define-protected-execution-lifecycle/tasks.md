## 1. Design and contract review

- [x] 1.1 The maintainer accepted the design direction subject to the three review corrections and authorized amendment preparation. Implementation remains blocked.
- [x] 1.2 Record the [authority inventory](artifacts/requirements-audit.md#authority-inventory-for-the-amendment) and resolve [decisions A–C](design.md) on trusted evidence, blocked repair and incompatible writer protocols. Distinguish quarantine, dependent admission and rollover. Preserve all-terminal joins.
- [x] 1.3 Prepare and independently review the [precise contract amendments](artifacts/requirements-audit.md#proposed-numbered-amendments) to CR-014a/018/019, DU-056/060, DR-014/015/038, MG-062–065, composition, provider, observability and acceptance requirements. Preserve predecessor records and distinguish existing obligations from new guarantees. See the [review dispositions](artifacts/verification.md#independent-amendment-review).
- [ ] 1.4 After contract approval synchronize `durable-persistence-and-outbox` (1), `durable-runtime` (3) and `quality-and-verification` (1). Reconcile canonical and numbered documents, traceability and provenance through the reviewed amendment process. Revalidate the full corpus.
- [ ] 1.5 Obtain separate authorization for implementation against that exact reviewed contract and evidence plan. Strict validation and the pending record do not authorize implementation.

## 2. Establish distinguishing tests after authorization

- [ ] 2.1 Preserve predecessor #128 and #138 controls. Exercise bare and attested #128 inputs separately under AC-671. Reproduce #139 with a blocked governance writer and #77 with deterministic placement, ordinary and delayed retries. Record intermediate versions, exact identities and expected failures before changing runtime behavior.
- [ ] 2.2 Extend the bounded lease model with clean retry election, worker handoff, non-entry, surviving effects and two-commit settlement. Require counterexamples for unsafe variants. Separate model results from native evidence.
- [ ] 2.3 Exercise the composition matrix in the verification plan, including child notices, sibling independence, both join policies, cancellation winners, lost acknowledgements, restart and receipt mismatch.

## 3. Implement only after the review gates

- [ ] 3.1 Preserve durable retry evidence and compatible admission checks across supported providers. Verify worker-independent certainty, no physical overlap and stable operation identity.
- [ ] 3.2 Apply exact disposition to all exits, including structural failure. Preserve the elected outcome, recovery wake, bounded repair path and controls. Verify interruption and stale-owner schedules at each write.
- [ ] 3.3 Gate protected outcome consumption and the child terminal commit. Preserve existing DAG, ephemeral and public behavior outside the approved changes.
- [ ] 3.4 Run provider and integration checks plus the original bounded two-host invoice and unattended 64-posting cases. Separate bare failures, trusted evidence and assisted drain. Record any unresolved behavior against its issue. Document the operational and compatibility consequences. Seek separate review before integration.

## 4. Release candidate only

- [ ] 4.1 During RC qualification only, run the 12-hour campaigns against the exact candidate packages. Preserve correctness, restore and drain requirements. Keep throughput, p95 and restore duration advisory. No endurance run is part of this design or pre-RC verification.
