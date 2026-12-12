## Context

The reviewed baseline is eb80892e. The model intentionally separates committed business facts, scheduling and lease authority. The database and host supply evidence for assumptions that sit outside the proofs.

## Goals / Non-Goals

Compare every observed business prefix, including order and node state, against Lean. Exercise stateful retries, abrupt database interruption, real overlapping calls, and targeted mutation controls. Keep the evidence reproducible. This work excludes non-DAG subsystems, unbounded liveness and a proof of C# equivalence.

## Decisions

- Capture durable records produced by the shipped host and provider. Translate identities and facts into model inputs, compare actual deltas and the stored checkpoint, and preserve the shortest failing prefix. Use explicit negative controls.
- Generate command sequences with FsCheck and shrink failures under deterministic replay. Keep the existing finite corpus as a stable baseline.
- Use dedicated disposable Testcontainers databases, retaining the data directory across restart. Read after reopening and retry operations.
- Record operation intervals with a logical counter. Search sequential explanations compatible with responses and non-overlap. Bound the number of operations so the search can finish.
- Run Stryker.NET on selected production rules with focused tests. Keep test dependencies out of production. Record the scope, survivors and reproducible commands.

## Risks / Trade-offs

External tools require pinned versions and Docker. A crash in a real deployment can occur at other points. Model projections omit some fields. Report those limits and distinguish detected mutations from tooling errors.
