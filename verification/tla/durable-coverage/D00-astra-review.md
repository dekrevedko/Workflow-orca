# D00 independent inventory and D01 test-design review

**Astra 6.2 verdict, 2026-11-28.** Approved the D00 inventory and the D01 test design. D00 may close. D01 remains unimplemented. Both G1 and G2 require a separate implementation-design review and approval before D01 product source changes.

## Reviewed cut

The branch is `codex/durable-tla-coverage-plan`. I verified revision `8e49d57b5ea3e2e61f6cbc7271415079d87664d8`, tree `cbdf5fde0b9c48baa077219326b6f4efc8c698df`, and ancestry of fetched master `131cfbd01e225c942ddc6d920839f812c0a3cbef`. The hashes below identify the reviewed bytes before final status and link updates.

| Reviewed input | SHA-256 |
|---|---|
| [D00 inventory](D00-coverage-inventory.md) | `8a005317c81f96a6a1e6b2cf819ca4bb321ba1647d2b1016bcb7a7c665a0aa51` |
| [D01 test design](D01-resumed-metadata-test-design.md) | `76c1edc0f1593803a0a0db36503d7bfa34e231a5ac43ffd65da80a6d140b9c49` |
| [Durable plan](../../../docs/implementation/tla-durable-verification-plan-2026-11-27.md) | `c41232d99239538e42dab7387a9fdbfe08133a90317b828e4b46b6b5e0edc9fd` |
| [Machine record](D00-evidence.json) | `8bc929d5c5487301fff82161a16e6bd340315913c669ad4c50291f28de4386c5` |
| [Evidence archive](evidence/2026-11-27-D00.zip) | `a488dbe145bcedd07a7a5f4c9b138bb25c01f889cfb792c1817f189ddc6d77e5` |

## D00 inventory

I independently reopened the 2,036,477-byte archive and verified its 792 unique entries against the index, CRCs, lengths and SHA-256 hashes. All 609 frozen source files match their Git blobs at the reviewed revision after checkout line-ending normalization.

I compared the eight raw MSBuild Compile sets with the declaration fixture and the eight discovery logs with their recorded identifier sets. The corrected total is 304 physical files and 1,320 declarations, including 215 active files with 899 declarations and 89 excluded files with 421 declarations. The durable project contributes 30 active files with 131 declarations and 55 excluded files with 284 declarations. The revised inventory also identifies the active owning OpenSpec deltas and the adjacent ephemeral change.

I read each final TRX and checked its hash, unique test names, individual outcomes, complete counters and native exit. Durable passed 158, Core passed 408, InMemory provider certification passed 162, and the four selected accounting guards passed. The exact 408 Core names match the E07 runtime authority. Two ClassData discovery identifiers each expand to 22 runtime cases. All 18 SDK, build, Compile and discovery commands reported exit zero. Strict OpenSpec passed 21 changes and 16 specifications.

For each of the 40 fresh profiles, I compared the retained module and configuration with the worktree and read its raw TLC log. The nine normal searches finished with positive state counts and empty queues. The 18 witnesses and 11 mutations produced traces for their designated invariants. Both assumption-removal configurations contain the sole property `Settles` and report temporal violations with stuttering traces. The four suites are wait handoff (6), event versus timeout (9), continuation lease (10) and step outcome (15). The inventory correctly confines these claims to their checked bounds, fairness and deadlock settings.

My review audited the collected executions. Six adjacent model families and seven workflow configurations received inventory credit. PostgreSQL, SQL Server, cold-process restart, hosted CI, migration and mixed-version interoperability have no fresh execution credit from D00.

## D01 test design

The design has independent expectations for the two match writers, whose command clocks supply the fact time. It differentiates inbound occurrence, original cause, the consumed event's own ID, command causation and outbound causation. The active-wait path exercises a matched journal tail and a later materialized pending checkpoint. Buffered registration exercises the atomic match and checkpoint. Both lead to observable business-step assertions. The tests distinguish an entered failed body from durable admission that expires before dispatch.

The positive-backoff schedule checks the exact consumed wait and durable pending state before firing the retry timer. This will catch an orphan missed by checking the retry context alone. The dynamic typed schedule challenges a genuinely new process with a descriptor absent from structural waits and publications and a wrong payload type with compatible JSON. The provider controllers, old-byte fixtures, kernel fallback and targeted source-removal controls supply distinct observable checks. The existing formal fragments cover ownership and elections. Direct field, codec and storage assertions address the value-level gap.

**G1 must resolve persistence and compatibility.** Capture old fact and checkpoint bytes at the baseline, specify new writers/readers and the behavior of absent fields, preserve fact identities and registered-wait fallback, and assess affected public/provider formats and any required OpenSpec amendment.

**G2 must resolve dynamic payload binding.** Establish a feasible cold-process binding design and decide how to satisfy the public descriptor/materialization contract. Existing codec and compiler registries take a known type as input. A forward lookup, name/version equality or in-process cache cannot establish that a new worker retained the awaited type. Keep the compatible-shape rejection and cold-process tests through that decision.

The inventory and test design have no outstanding review blockers. This verdict authorizes the final D00 status and review-link updates in the three reviewed planning documents and their planning/evidence commit. D01 source, new tests, model changes and provider qualification require subsequent authorization and review.
