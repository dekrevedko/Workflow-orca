# Declared DAG output decoding and present-null input

`DagScheduler_EagerlyDecodesUnusedDependencyAndPreservesNull` exercises the
DG-P08 materialization and null cases. A scheduler admits two roots and stops.
A host without the DAG role runs and joins both children. Their real committed
outputs include an exact present `null` and a readable value of `17`.

The replacement scheduler uses the same binding. After both outputs commit,
the test makes the constructor reject the recorded `17`. The dependent that
would only read the successful null output still fails before its mapper
runs, because both outputs are declared direct dependencies. It has one
`DAG_INPUT_MAPPING_INVALID` record and no mapped input or child. This
exercises an ordinary materialization failure with valid storage framing.

The other dependent reads the null output successfully. Its admission has
present `null` bytes with the declared input key and expected fingerprint.
Its child starts from the same bytes and receives null in `Init` exactly once.

The focused Release case passed on in-memory, PostgreSQL and SQL Server.
