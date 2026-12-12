# P05 promotion recovery qualification

The refined schedules exercise isolated PostgreSQL 17 and SQL Server 2022 schemas
using real provider initialization, hosted promotion/sweep services and native
workflow, governance and outbox reads. The prepared source is
`78f68c06c1f1282f776428455e77442809735e61023f204d71055d5fc277e8c7`
on `9607e041033db1dfe6d7bfb5cfa51859fb47f05d`.

Cold recovery disposes the producer with its promotion hint still queued. A cold
root with a distinct empty queue adopts the native reservation through its hosted
sweep; a separate hosted dispatcher claims the exact committed continuation.
Before adoption, native B rows are all dispatched and unleased, with matching
observed claims and successful marks. Their bytes remain unchanged across resize.

The race holds B's first physical protected body while C queues. After B's first
release commits, a test gate holds its actor at C's native reservation. An
independent actor drives C to the exact `c-0` business wait while B's workflow
position remains fixed and its second queue entry does not yet exist. B then
queues its second occurrence behind unchanged A and C tickets. The saved stale
hint cannot activate that occurrence. The current hint and a sweep propose at the
same W; exactly one native append wins and the other returns the exact version
conflict. Replaying the current hint before dispatch makes no further adoption.

At the adoption-before-claim boundary, H is the sole new nonsettled B Continue;
prior dispatched B rows are unchanged. H is claimed and marked with attempt 1.
After its driver runs, it is dispatched and unleased. The driver creates three
additional B continuations in these observations; the singleton assertion does
not extend to those later records and does not claim total outbox quiescence.

Every physical protected-step invocation records the actor, operation, attempt,
lease owner, registration sequence and immutable ticket group. Raw W and G prove
an in-flight matching operation and held ownership, with the same actor's B4
sequence before entry. The body returns and reaches its named business wait.
The fixture records unexpected physical entries before asynchronous proof reads
and propagates proof failures to the controller with the original stack.

The qualification runs passed 29 positive rows and eight exact mutation failures:
four new schedules, six inherited provider flanks, three normal InMemory paths,
and sixteen source-control passing flanks. Controls omit enqueue, omit only the
sweep's adoption call, omit hosted hint drain, or treat the stale occurrence as
current authority. The sweep control retains the original eligibility guard.
Every negative reaches its named observed boundary with balanced service joins.
All sixteen TRX counters, discovery sets, compiled owner identities and source
restoration checks are required; timeouts and different failures earn no credit.

Astra 6.3 reviewed the source and raw evidence in the same authoring session.
These reviews are technical peer reviews, not outside-author acceptance or
independent test execution. The original prepared archive remains historical.
New raw evidence stays in ignored run output. The compact refinement receipt
records its digest and qualification limits. Final committed-source hosted
qualification remains P08; P04 separately owns database-process crash evidence.

[Refinement receipt](P05-refinement-qualification.json) and
[historical prepared archive](P05-prepared-evidence.zip), SHA-256
`b36c03d206571e44103512385547760e3ab50187c489a1ab9585b28dce8b90e3`.
