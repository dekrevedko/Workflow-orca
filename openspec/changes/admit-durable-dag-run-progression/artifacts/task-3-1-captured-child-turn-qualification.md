# A captured child bridge keeps its turn and admission limit

Base `aae5ab5f`. A real admission leaves one DAG child active. A
prepared receipt for the next ready node returns `CapacityDeferred`
through a child bridge bound to a limit-one turn, and the complete
run history stays identical.

After that turn releases, a genuine newer admission fence is active
with a limit-two bridge. The old bridge raises
`WorkflowConcurrencyException` and cannot change the journal. The new
bridge uses the same prepared input receipt and commits the expected
child identity and input bytes once.

The focused Hosting case passed on the in-memory provider. It extends the
replacement-scheduler evidence with the direct captured-turn boundary
under DG-P16. The Release build, strict OpenSpec and exact source
crosswalk passed.
