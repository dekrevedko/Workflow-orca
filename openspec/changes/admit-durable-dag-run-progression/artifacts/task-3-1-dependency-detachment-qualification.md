# Shipped DAG mapping uses detached direct outputs

`DagScheduler_UsesOnlyDirectDetachedResultfulOutputs` uses a one-slot DAG
with two direct resultful prerequisites, one resultless prerequisite and an
unrelated resultful node. The committed graph declares exactly the first
three dependencies for each of two consumers. The unrelated output is
already available before either consumer is admitted. The resultless node
has neither an output contract key nor a committed output.

Both mappers pass through the shipped runtime view's exact output-map
checks and observe `11` and `7`. The first mapper changes its copy of the
first dependency to `111` and commits `118`. The second still reads `11`
and commits `18`. Each child starts once with the exact admitted bytes.
The original join and checkpoint still contain `11`, and a separate
public-read mutation also leaves the stored value unchanged.

The focused test exercises the production bridge on in-memory, PostgreSQL
and SQL Server. The compiled adapter harness supplies the negative
dictionary-shape cases, and the [dependency decoding case](task-3-1-dependency-output-qualification.md)
qualifies the ordinary eager decode failure separately.
