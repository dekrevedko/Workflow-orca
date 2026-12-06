# G03 — local and native admission authority

Status: six focused native schedules, four source controls and all 174 ordinary
Hosting rows pass; compact final review pending. Executed base: `2bded60b`,
on master `b505c64f`. Incoming master `90dbb335` was fetched during qualification;
it changes publication documentation, Infrastructure guards and resource evidence,
not the runtime/Hosting inputs of these executions. Integrate after this coherent
case checkpoint and retain the executions' original source attribution.

The three providers each run two distinct schedules. In the local schedule, an
existing logical DAG admission fills limit 1. A single prepared node-2/input-42
receipt returns CapacityDeferred without append. After the turn ends, its old
captured bridge rejects locally before append. A new higher fence at the same
journal version and limit 2 commits the same original receipt exactly once.
The slot is logical StartAuthorized ownership; no physical child body ran.

The native schedule freezes a valid F1/version-2/limit-2 admission batch just
outside the real backend. Retire F1 and acquire F2 without a journal write, then
forward F1's original batch. All three providers reject it with the exact native
`DAG_STALE_FENCE` diagnostic, no checkpoint/tail/input change and no persisted
notice for its attempted outbox ID. Before repair, admission then throws the
legacy concurrency exception instead of returning its closed StaleFence result.
Each provider's local schedule passes and native-cut schedule fails at that
intended classification assertion. `red-final.trx` and `native-red.xml` use the
same archived red fixture with the unknown-purpose preamble. Earlier `red-2`
predates that preamble and retains only historical diagnostic credit.

Only admission's returned-error translation changes. Exact native failure codes
retain their existing mapping; the leading token is unpacked only for
`WorkflowConcurrencyException` with `WF-LEGACY-CONCURRENCY` and a nonempty token
before the first colon. Unknown protocol/storage failures still throw their
original error. A genuine live wrong-purpose turn verifies that behavior on all
six repaired rows. The leading hypothesis was this code/message mismatch;
retired-fence authority and corrupt receipt/version were alternatives. The actual
native refusal plus higher F2 at unchanged V and the healthy local receipt case
distinguish them before translation is repaired.

All six repaired rows pass. Independently read checkpoint node 2 and its one
InputAdmitted record agree on state, bytes, fingerprint and deterministic child.
The winning attempted batch uses F2 and original V; its exact outbox ID matches
the claimed actual start notice, with expected owner/payload and null routing.
The original start remains held, both earlier nodes are unchanged, and all
three deterministic child streams/checkpoints remain absent. Child notice IDs
are freshly generated; this proves intent-to-durable-notice binding, not a
deterministic notice-ID recipe or physical execution.

Four actual source faults are killed in InMemory: omitted capacity validation,
bypassed retired local turn, missing coupled start before framing, and removed
native failure translation. Five intended failed rows and three unaffected
mutation rows are bracketed by sixteen passing rows across eight clean flanks.
The omitted-start local schedule commits input but finds no actual durable start;
the native-cut schedule catches its empty proposed outbox before forwarding.
Do not invent a provider-side paired-notice check: the backend commits the
supplied correctly framed effects and does not synthesize missing work.

The first omission classifier conservatively stopped because it expected a
protocol rejection instead of the actual empty-notice assertion. Source was
restored in finally. The already complete capacity/local-turn groups remain
credited; complete corrected omission/translation groups ran in `controls-rest`.
`controls-final.json` names the twelve exact credited directories. The incomplete
omission group receives no credit. Both production files are restored exactly;
only admission's reviewed normalization is an intended runtime diff. No new
model, genuine version-race, SQL mutation, process kill or physical-body claim is
made. G04 and G08 retain their own modeling and final-head hosted gates.

The full ordinary Hosting run passes exactly 174 unique expected names with
zero extra/unexecuted rows and all sixteen counters retained. The strict
repository TRX validator accepts them. D07 inventory maintenance preserves all
prior names, source entries and ten Docker rows; it adds two non-Docker rows,
four separately excluded explicit rows/one method, and the one fixture file.
Counts are 174 = 164 + 10, with 58 explicit rows excluded across 22 methods and
64 source pins. The wrapper's digest/counts are updated and its script parses;
full clean-wrapper and actual-final-head hosted execution remain G07/G08.
