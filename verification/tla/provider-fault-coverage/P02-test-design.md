# P02 — persisted intent after an uncertain provider response

Design source: `3980eaf793716f92a956f9c1651d0cd71dc4200f`.
Status: P00 design approved; the a1ddb9d3 refinement below is approved by
same-session Astra 6.2 for tests-only implementation. No native execution is
credited by this design.

## Authority

The durable contract supplies persistent StartIdempotencyKey bindings and global
normalized EventId identity. ProviderCommitBatch itself has expected-version CAS,
not a generic command-result receipt. A lost reply cannot turn a later W or CAS
conflict into proof that this caller's intended mutation committed.

Keep caller knowledge separate from actual provider state. Use the same visible
IOException at the selected API response boundary for three schedules:

1. **No commit:** the controlled request is refused before its native operation.
   Prove that absence independently; P01 supplies actual in-transaction abort
   evidence separately. The subsequent supported retry may create its binding.
2. **This intent committed:** await actual native success, retain its result and
   committed binding/facts, then discard only the response. A new owner retries
   against the same database and must identify the exact original intent.
3. **Competing intent:** after the refused request, a separate owner wins a binding
   with changed intent. The new observer sees the same W as in the committed arm,
   but must report the defined conflict rather than adopt that different intent.

This is an actual committed operation plus injected provider-response failure.
It is not a physical wire-level COMMIT-ack experiment or arbitrary automatic
replay of a non-idempotent ProviderCommitBatch.

## Initial native selections

Exercise both PostgreSQL and SQL Server with new independent store/service roots.
Use two actual identity protocols, not a newly invented test receipt:

- **Public start binding:** same validated StartIdempotencyKey.Value (ordinal
  identity; whitespace is rejected, not normalized), definition/version/plan
  fingerprint and input fingerprint reconcile to the original instance. Changed
  input or definition intent produces the typed conflict. Compare the exact
  saved binding and one original WorkflowStarted identity; do not manufacture an
  existing start from whichever projection happens to have an equal version.
- **Global inbound EventId:** the provider's actual normalized acceptance result
  can commit before its caller receives the injected failure. Exact normalized
  repeats return Duplicate; changed descriptor/route/cause/occurrence/payload
  intent returns the defined EventConflict even if the original target no longer
  has that active wait. A received durable inbox record need not already have
  been applied; inspect its actual stage before claiming match/continuation work.

Each protocol has the three schedules on both providers: twelve initial rows,
refined only against actual compiled API outcomes during the design gate. Include
the already adequate `DurableHandoffCertification` before-match and actual
after-match-commit/lost-response tests as separately qualified regressions for
matched-fact, pending resume and durable outbox ownership. Do not relabel their
internal command boundary as a public synchronous match RPC.

## Schedule, cold observer and forbidden effects

Capture the original key/EventId, immutable intent and expected independent
fingerprints before the fault. Tag the selected provider operation so startup,
initialization or an unrelated append cannot consume the injector. Record native
success before throwing only in the committed arm. Match the outward failure
identity in all arms; record the distinct actual provider observations separately.

Dispose the first application root, create an independent root and read the real
provider before retrying. Include the equal-version/different-binding challenge.
Actual successful StartOrGet can drive after persisting its binding; therefore
observe a matched staged or parked position in both arms and record their actual
equal W, rather than inferring equality from the two start-return paths.
For start, require one correctly bound instance and original start record, no
orphan losing stream and correct definition/input identity. For EventId, require
one original normalized fingerprint and target lineage; duplicates/conflicts must
not consume a successor wait or change the original committed record.

A retry can legitimately drive previously committed runnable work. Assert exact
fact/instance/inbox/continuation identity and one permitted business transition,
not blanket no-writes if normal recovery requires a new winning continuation.
Keep resource/physical settlement and original user side effects within their
existing contracts; no exactly-once external side-effect claim is added.

## Oracle and evidence gates

The committed and competitor arms deliberately have indistinguishable visible
failure and observed version. The correct result differs because their durable
binding/bytes differ. A version-only recognizer must fail the named intent-owner
assertion. Use an independently authored expected intent and cold store queries;
do not derive the expected winner from the same projection or helper being tested.

Where source controls can safely change the actual classifier, mutate only that
owned source in an isolated candidate, require the intended failed assertion and
restored passing flank. An unreached injector, setup failure, compile error or
timeout is not an intended red. If existing source is correct, new schedules and
fresh qualification close the case without a gratuitous runtime change.

Retain exact compiled names/owners, actual process commands/exits, native provider
result and fault boundary, original/competing bindings and raw record IDs/bytes,
all sixteen TRX counters, source identity and joined cleanup. No new model is
proposed while this exercises the existing durable identity protocol. Introducing
a new independent intent/result state would reopen the formal design gate.

## Public-boundary refinement at a1ddb9d3

The native winning START append may lose its reply before the start service
caches its result or the driver executes. In the competitor schedule a separate
public caller uses changed input and loses its own reply at that same committed
boundary. Cold queries must observe the actual original binding, start fact and
W1 before either retry can drive. The original refused candidate must have no
orphan stream. A cold retry returns typed Accepted (new/existing) or Conflict;
the latter must identify recorded and attempted fingerprints and leave the
winner's journal and author-entry count untouched before retrying its true intent.

Ingress accepts into the actual Received inbox boundary before best-effort
inline matching. Keep EventId, occurrence, descriptor, correlation and route
fixed and change only causation for the competing normalized intent. Observe
Received and unchanged parked W before retry. Two sequential waits share the
same contract/correlation but have distinct persisted occurrence IDs. Confirm
the first matched EventId/WaitId and second parked checkpoint from real facts;
repeats and conflicts cannot consume the second occurrence. A fresh EventId
settles it. After terminalization, the exact winner remains Duplicate and changed
cause remains EventConflict. Inline delivery exceptions may be swallowed, so
Accepted/Duplicate alone cannot prove matching or business completion.

Challenge the actual input-fingerprint and envelope-fingerprint classifiers in
isolated source candidates, with the intended identity-owner assertion and
restored positives. These are existing identity protocols; no new model state
or generic exactly-once retry behavior is introduced.
