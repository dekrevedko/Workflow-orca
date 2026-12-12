# DAG validation in Lean

This pilot checks the dependency rules in
[DagRunValidation.GraphNodes](../../src/OrcaCore.Runtime.Protocol/Durable/Dag/DagRunValidation.cs).
It adds no production dependency. Lean uses repeated ready-node removal. The C# validator uses
indegrees and a queue. Only the accept/reject decision is compared.

## Run locally

From this directory, use Lean and Lake matching [lean-toolchain](lean-toolchain) and a
.NET SDK compatible with [global.json](../../global.json).

```powershell
lake build
dotnet run --project Compare -c Release -- .lake/build/bin/dagcheck.exe
```

On Linux and macOS omit the executable suffix. The [Windows CI job](../../.github/workflows/lean-dag.yml)
runs both commands. When upgrading Lean, update the release checksum in that workflow too.

## What Lean proves

Row i lists the direct dependencies of node i. For example, `[[1], []]` means node 1 must
precede node 0. An edge points from a dependency to its dependent. A cycle is a nonempty
path from a node to itself. The empty graph is valid.

[Orca.Dag.validate_iff](Orca/Dag.lean) proves that the executable validator accepts a finite
list of rows exactly when both conditions hold.

1. Each row contains distinct, in-range natural numbers and excludes its own ordinal.
2. The graph has no cycle.

For soundness, every edge increases the position in a checked order. A cycle would force
a position to be smaller than itself. For completeness, count each node's strict ancestors.
This count increases along every edge in an acyclic graph. A remaining node with minimum
count is ready, so the algorithm can always remove a node until none remain.

[Checks.lean](Checks.lean) runs examples and checks the theorems' transitive axiom dependencies
against propositional extensionality, quotient soundness and classical choice.
The ancestor count is used only in the proof.

## What the C# comparison tests

[Compare](Compare/Program.cs) sends one JSON graph per line to the Lean executable and
constructs a production DagRunGraphV1 with the same rows and valid metadata.
The corpus covers every adjacency matrix for zero through four nodes, including self-loops,
in ascending dependency order, plus nine five-node examples. These include repeated and
out-of-range ordinals, unsorted dependencies, and disconnected components.
Expected result for this corpus is 66,076 agreements with 577 accepted and 65,499 rejected.

The comparison is bounded evidence for C# conformance. The proof covers the Lean function.
Negative ordinals fall outside the natural-number input format and cause a CLI input error.
Node metadata, persistence, scheduling, cancellation and replay are outside this pilot.
