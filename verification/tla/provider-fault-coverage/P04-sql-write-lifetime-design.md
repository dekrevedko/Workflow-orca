# P04 SQL document-write failure lifetime

Astra 6.3 reviewed this internal behavior change separately before implementation.
It preserves a native SQL exception escaping the acquired document-write body when
transaction or connection disposal also fails. Acquisition, non-SQL, cancellation
and successful-body cleanup retain the original nested-lifetime precedence.
Transaction and connection disposal are each attempted once, in that order.
No result mapping, public signature, schema, protocol, retry or commit-outcome
certainty changes. Workflow, resource-pool and governance document writes share it.

PR-010 and PR-050 in docs/specs/10-provider-model-and-extensibility.md and the
canonical durable-persistence-and-outbox capability retain conflicts, atomicity
and provider ownership. They do not mandate CLR cleanup exception precedence.
This deliberately new diagnosis behavior is disclosed in prerelease notes and
has an explicit pre-implementation design/spec review; no capability text is
silently changed. The helper and diagnostic record are internal implementation.

The selected SQL exception keeps its object and stack. Its Data contains typed
cleanup outcomes under OrcaCore.SqlServer.DocumentWriteCleanup.v1. A weak current
report record rejects collisions, changed attachments and reused exceptions for
qualification while retaining the original Data. Diagnostic failures cannot skip
resource disposal or mask the primary. Fallback tracing includes phase and type.
A metadata record or an exception never establishes whether COMMIT took effect.

P04 retains the actual original native command exception by reference, matching
its tag, operation and native client connection. Command error transaction IDs
may be null after failure; native controller staging identifies the transaction
before the cut. P04 does not replace the writer outcome with a diagnostic event.
All positive and named comparator-negative runs require cleanup metadata and
complete joined controller teardown. Unknown secondary errors remain failures.

A single transaction secondary may match the observed connection-closed
InvalidOperationException, or the separately observed cf6 rollback NRE. The latter
requires exactly the native Linux 0/20/0 receive-terminated primary with null inner,
the exact first Rollback frame, both transaction Dispose overloads, SqlTransaction
Dispose, DbTransaction.DisposeAsync and the real qualified helper frame. It never
allows an outward NRE or a connection secondary. Both original cf6 hosted rows
remain failed. The older 8b historical NRE is not equated with those observations.

The deterministic lifetime matrix uses actual server-produced SQL exceptions and
controlled synchronous/asynchronous disposal faults; its synthetic cleanup is
not database-outage evidence. Removing the actual helper body-preservation catch
causes nine specified failures, with all 49 rows passing on restored flanks.
Modeled secondary classifier positives/negatives are separately labeled artifact
checks and earn no runtime or native-secondary execution credit.

Prepared evidence is tied to its full source manifests. Publication bookkeeping
and final hosted campaign qualification are separate. Reviews are same-session
technical reviews by Astra 6.3, not outside-author acceptance. P05-P08 remain in
the saved area plan and no merge or release is authorized by this checkpoint.
