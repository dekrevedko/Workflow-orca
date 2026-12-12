## 1. Cancellation
- [x] 1.1 Preserve V1 replay and reject fresh non-running cancellation appends.
- [x] 1.2 Exercise receipt retries, host duplicates and historical compatibility.

## 2. Traceability
- [x] 2.1 Map requirements to production, proof and test symbols.
- [x] 2.2 Check references in CI and exercise a broken reference.

## 3. Integrated verification
- [x] 3.1 Compose the executable single-run model and prove replay and ownership properties.
- [x] 3.2 Check admission, cancellation, single joins and terminal invariants across histories.
- [x] 3.3 Run clean proof, comparison, host, provider and strict spec checks.

## 4. Distributed and generated checks
- [x] 4.1 Implement the TLA+ model, run TLC and demonstrate a negative control.
- [x] 4.2 Generate deterministic DAGs and runtime histories, minimize discrepancies and test the failure path.
- [x] 4.3 Wire both into CI and document coverage, bounds and reproduction commands.

## 5. Canonical review

- [ ] 5.1 After review, synchronize `durable-persistence-and-outbox` (1) and refresh the provenance checkpoint.
