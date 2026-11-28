# E05 — public structured joins and bounded item admission

Date: 2026-11-27. Status: complete; independently reviewed by Astra 6.2.

Tested checkpoint `7a18589d8e6fb6a20e4039b4e0094d81afabbd0d`, tree
`291c81f08a76a329cd298b609a945d04bdb2b6e0`, includes master
`2e1afcc2f70e71e6554074a785984c8ccb64b121`, unchanged at entry, implementation,
review and closeout fetches. Design was approved before implementation at
`27e560fd`; the T03 supplement was separately approved before adding its rows.
No production repair was needed. Three new declarations add 34 executed rows.

## Results and evidence

| Check | Actual result |
|---|---|
| Entry structured-execution baseline | 41/41 passed, zero skipped |
| Final complete ephemeral suite | 659/659 passed, zero skipped; 75 structured-public rows, including 34 new |
| Selected inventory/accounting/OpenSpec/shutdown guards | 27/27 passed, zero skipped |
| Eight finite normal TLC searches | All completed, 2,056 generated / 831 distinct states across searches, zero queued |
| Ten reachable witnesses | Exactly their expected unreachable-predicate violations |
| Six model mutations | Exactly the independently named safety violations |
| Runtime reverse item order | Six exact ordering failures, 18 adjacent passing rows |
| Runtime parked-slot release | Two exact admission failures, one straight-line passing control |
| Runtime repeated merge invocation | Six exact merge-count failures, 18 adjacent passing rows |

The [manifest](E05-evidence.json) lists exact discovered names, model outputs,
source provenance, negative-control inputs and 122 retained file hashes. The
[portable archive](evidence/2026-11-27-E05.zip) is 381,223 bytes, SHA-256
`09797a022e42ffbd70b639c0075ac75dd5593ebf02fea9c518b7ed82171e8178`.
Every archive entry was reopened and checked for its exact length and hash.
The model runner records the frozen revision and an empty tracked diff.
Production mutation checkouts used that same revision, restored original bytes,
and were removed only after clean status was verified. Their replay script and
raw TRXs are retained. No new package-source fingerprint was required because
production source is unchanged. E04's core/package qualification is historical;
E05 does not claim a new core or package-feed run.

## What the new runtime cases establish

T01 exhausts six completion permutations for three children under each public
shape and join policy. Children 0 and 2 fail, child1 succeeds. Every pre-final
cut remains Waiting with zero merge and zero parent continuation. WhenAll fails
with detached causes ordered 0,2 and never merges. WhenAllOutcomes commits one
merge/continuation over [failed0, succeeded1, failed2] in index order. Actual
business completion order is checked against the selected permutation.

T02 uses the actual last child's asynchronous named business body. Public cancel
or terminate signals its captured execution token and queues its real lane item
before the body is released. The last ingress observes the signalled execution
cancellation, no join publishes, and the public terminal result wins. The adjacent
completed-first rows await the entire final lane turn before the public command:
AlreadyTerminal preserves exactly one merge and continuation. All eight rows await
instance settlement; cleanup opens gates and drains commands under nested finally
before asserting host shutdown Completed. No artificial scheduling cut is inserted
inside synchronous child-terminal/merge/parent-resume processing.

T03 connects the failure-refill witness to runtime: three descriptors, limit two,
item0 parked, item1 ordinarily failed. Its freed slot admits item2 while item0
remains parked. Snapshots require waits {0,2}, then {0}, with no merge/continuation
at either cut. Releasing0 yields the selected failure or one ordered outcomes
merge, then settlement. Existing compiled tests retain successful permutations,
empty joins, codec isolation, quantum/retry scheduling, parked admission controls,
ordinary wait-all failures and throwing projector/merge credit.

Definitions, handles and commands use accepted public authoring. Live event ingress
uses the existing internal router and earns internal integration credit only.
The similarly named old structured tests and core reducer/reference files remain
excluded; their names supply no execution credit.

## Model correspondence and limits

The [model/crosswalk](../ephemeral-structured-join/crosswalk.md) separates all
created fixed branches, admitted indexed items, runnable path grants and parked
work. Finish records an outcome, refills descriptors and selects the final join
atomically with respect to other lane commands. Both policies use two fixed
branches at one path token, three ForEach descriptors at limits one and two, and
the empty snapshot. Physical late-body ownership composes with E01–E04 and is
not inferred from logical scope pruning. No fairness or eventual external-return
claim is added; an admitted item may depend on pending work indefinitely.

The transition recursively scans its committed child facts into identity/tag
records. The separate contract derives a positional identity/status vector and
ordered failure projection. PolicyDecision requires exactly one merge/resume
for a completed successful join, zero for a failed All join, and forbids Active
with every child terminal. Its skipped-decision mutation leaves the actual final
decision absent and is caught even though quiescent stuttering is otherwise legal.
Other mutations challenge completion-order output, premature failure, parked slot
release, repeated merge and recovering an All failure as success.

Model review corrected a draft impossible order (3,2,1 with only two initial item
slots) to reachable order (2,3,1), strengthened the reverse aggregate witness to
require both failures, and removed a self-referential output oracle. These are
model/design refinements, not discovered runtime bugs. Callback failure models a
precommit return-projector boundary; throwing merge remains runtime-only credit.
The first T02 attempt expected an ordinary routing return after cancellation;
the source intentionally propagates execution cancellation. Its retained diagnostic
TRX has four failures/28 passes. The final oracle explicitly observes the actual
signalled non-test token. All final runtime rows pass.

Qualification is finite safety plus the recorded executable schedules, with
arbitrary eligible turn selection instead of a fairness proof. Internal/historical
WhenFirst/WhenAny/FailFast have no accepted public coverage. Broader wait/timer
rollback and the resumed causation contract discrepancy remain E06 work.

Inventory: 436 physical files / 1,818 declarations; 280 active files / 1,130
declarations. The 866 retired rows and their independent disposition digest are
unchanged. [Final Astra review](E05-astra-review.md) records independent acceptance
and exact closeout hashes. Continue automatically with E06 after master sync.
