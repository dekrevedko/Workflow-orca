## Context

The reducer validates the source state inside the changed-node loop. An empty change set skips that check. The host already observes duplicate cancellation before and inside a turn. Both SQL providers and the in-memory provider call DagRunStoreRules.Append.

## Goals / Non-Goals

Keep exactly one new barrier per running epoch, retain historical V1 reads, and verify the single-run safety properties across modeled histories. Database transaction isolation, physical invocation counts, queue fairness and progress remain outside this proof.

## Decisions

- Enforce Running for a fresh cancellation in the shared append path after operation lookup and existing turn checks. Tightening the historical reducer could reject data that older releases wrote. Host-only enforcement leaves direct appends inconsistent.
- Preserve the operation fingerprint and existing receipt lookup order. An old owner may observe its prior result without acquiring authority to make a new write.
- Compose the executable Lean rules with an ordered journal and logical turns. Model stored facts and successful writes separately from command attempts. Include rejection or unchanged outcomes for repeats. A journal reconstruction must agree with the current business snapshot. A valid checkpoint is assumed.
- Map each safety claim to names in the spec, Lean proofs, production source and tests. Validate the references in CI and explicitly label bounded evidence. A standalone proof cannot establish equivalence to the entire hosting stack.

## Risks / Trade-offs

Older writers may still accept the redundant append during rollout. Upgrade writers together. Regression tests exercise historical replay and the host observation path separately. Guard against vacuous proofs with successful, failing and interrupted execution examples.

## Migration Plan

No data conversion is needed. Deploy updated providers with the host. Rollback restores the previous write policy and retains the same readable format.

## Distributed and generated evidence

TLC explores a small finite state space under explicit scheduling assumptions. Check safety without fairness and state any progress assumptions separately. Seeded differential runs compare the C# production rules with compiled Lean and shrink failures while keeping their input shape. These checks complement the inductive single-run theorems.
