# G04 — prepared mapping and admission

Status: formal and native focused gates pass; final compact packet review pending.
Base: `d13c747039cad54c900b8c6a87385d36453273c1`, after the reviewed integration of
master `90dbb335`. No persistent production change is made by this case.

The frozen module SHA-256 is
`5f64fe662c9b7ca3a0d903aed008faaba3119b4428f24de5342f2b3cea044668`.
Astra approved its scheduler/direct/captured distinctions and static state-view
forward-closure before qualification. Scheduler mapping/submission observes spare
capacity, calls admission directly, releases its exact grant and obtains a newer
one on retry. Only the separate captured bridge uses local-active validation;
native authority remains independent. Witness configurations exclude direct-call
shortcuts when asserting scheduler behavior.

## Formal execution

| Normal layout | Generated | Distinct projected states | Queue | Native exit |
| --- | ---: | ---: | ---: | ---: |
| Ranked A/C/B, two issuers | 28,085,550 | 4,977,760 | 0 | 0 |
| Independent A/B, two issuers | 12,871,668 | 2,309,502 | 0 | 0 |

Total: 7,287,262 projected states across two separate layouts. The ranked search
took 320.57 seconds with a 900-second budget; its same-source 300-second timeout
is explicitly excluded. Independent search took 142.93 seconds. Bounds did not
change. Both use the pinned TLC v1.7.4 JAR and private Temurin 21.0.9+10 JRE,
one worker/seed 1/fingerprint polynomial 0. No temporal/fairness result is claimed.

All nine mutation profiles and six witness profiles produce native exit 12 and
exactly their sole named invariant violation. The rank fault reaches the native
rank defense at current V/live fence after B queued before A's join. Invalidation
discards B and remaps only after C admits. The independent witness observes a
real conflict before committing the same once-minted scheduler nonce on a newer
grant. Other witnesses cover direct lower-limit withholding/release, native fence
recovery, barrier retention and foreign rejection followed by a later own mint.
Copied/foreign mutation traces expose wrong frontend responses with no stored
input; do not describe those traces as unauthorized durable commits. The input
binding mutation stores coherent 43/fp43 instead of its issuing receipt's 42/fp42.

`SourceView` preserves source guards/core successors, each safety predicate and
transitive selected witness monitors. Unused historical numbers do not feed
behavior; per-attempt buffers are cleared only after return and overwritten before
reuse. Astra checked that closure. Supplemental one-host scheduler searches both
complete safely without/with the view (3,575 concrete versus 2,455 projected
states); this comparison is supporting evidence, not the closure proof itself.
No search constraint silently discards states. Deadlock checking is disabled for
the deliberately finite environment, and no deadlock-freedom claim follows.

## Native correspondence

Eighteen shared provider rows pass, six each on InMemory, PostgreSQL 17 and
experimental SQL Server 2022. They exercise shipped rank discard, mapper retention
through version/capacity deferral, lower replacement limits, raw fenced append/
addressed notices and cancellation/integrity. Four original Hosting correspondence
rows also pass. Those exact source inputs are bound separately to the parent Git
tree: the generic TLC runner manifest omits relevant DAG runtime/fixture paths
and is not presented as their authority.

The additional foreign-receipt design was reviewed because `with { }` copy
rejection cannot detect a mistakenly static reference-keyed registry. Two real
service roots share persistence, not coordinator/admission instances. A's exact
strongly held object returns CapacityDeferred on A's limit-1 turn, proving it is
registered there. B's different-owner, higher-fence turn at the same V has spare
capacity but rejects that same object with IntegrityConflict and no persisted
effect. B then mints its own distinct object after rejection and commits once
under the same B turn/V. All three providers pass. Independent journal/checkpoint,
input/fingerprint/child, actual start and all three unstarted child-stream reads
support the result. This is an in-process internal port test, not a public receipt
transfer feature or process-restart proof.

Making only the registry static fails the new InMemory case (Committed instead
of IntegrityConflict) while the existing copy-rejection case still passes. Both
tests pass on each restored flank: one killed runtime mutation, one intended
failed row, one unaffected row and four passing flank rows. Source is restored
byte-for-byte. The new fixture's first compile attempt had a nullable logging
expression; it earns no execution credit.

The full ordinary Hosting suite passes all 175 unique required rows, zero skipped
or extra rows, all sixteen counters retained and the strict TRX validator passes.
D07 retains all earlier names/pins and ten Docker rows, adding one ordinary row,
two explicit rows/one method and one source file. Counts are 175 = 165 + 10,
with 60 explicit rows excluded across 23 methods and 65 LF source pins. Wrapper
maintenance changes only reviewed digest/counts, and the script parses. The
ordinary suite freshly includes the five Hosting correspondence identities;
together with eighteen provider rows and two explicit foreign rows there are
25 distinct focused identities, not 26 new cases. Repeated copy checks remain
repeats, not additional coverage.

## Limits and retained evidence

This is bounded safety/reachability with fixed typed input representatives, an
atomic native-append abstraction and assumed authoritative A/C joins. It is not
a runtime refinement, arbitrary-input/graph proof, physical exclusion proof,
process/database restart or fairness/SLA result. Several shipped native fixtures
start/park children; the new direct foreign fixture deliberately leaves pumps
stopped. Native mapper counts plus stored bytes establish no reevaluation, not
receipt nonce introspection. No SQL source mutation is credited. Superseded
drafts, aborted runs and the initial ranked timeout receive no qualification.
Clean-wrapper and actual-final-head hosted gates remain G07/G08.
