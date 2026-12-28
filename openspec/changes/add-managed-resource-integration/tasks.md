## 1. Deferred adoption

- [ ] 1.1 After step admission is stable, document an application that cannot use split steps effectively. Review the operation contract, session identity and replay implications separately from v1.
- [ ] 1.2 Only on independent adoption, synchronize `workflow-contracts` (3) with numbered sources, future-capability registry, matrix, API ownership, acceptance criteria and provenance. Preserve other pending work.

## 2. Boundary and failure tests

- [ ] 2.1 Add consumer tests for an explicit managed service, tenant key resolution and session reconnect. Reject direct and hidden A+B/C, protected-scope and nested collisions including aliases and async hops.
- [ ] 2.2 Build a bounded adapter experiment using the same catalog, exact call history, cancellation, expiry and control fences. Prove a live parent cannot retain a completed child grant.
- [ ] 2.3 Test worker starvation, cancellation before entry, late physical return, lost commit reply, caller retries and whole-step recovery with one idempotent receipt. Reject unsupported partial-stack restoration.

## 3. Adoption evidence

- [ ] 3.1 Publish runnable split and managed versions of the compute/save/notify example and a tenant-aware adapter. Document ownership, hidden calls, replay and stable-session limitations.
- [ ] 3.2 Compare checkpoint bytes, worker occupancy, repeated calculation, throughput, p95 and failure recovery. Record a separate go/no-go decision, provider scope and rollback evidence before any supported API.
