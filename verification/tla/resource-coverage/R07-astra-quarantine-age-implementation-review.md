# R07 quarantine-entry timestamp implementation review

All three Astra6.2 inventory/formal/provider peers APPROVE bounded candidate tree
241b0aeb23db19a57bf4ee298a0f67686f272d48 on parent9271c7b3. Each independently
matched all twenty changed Git blobs,729 archived payloads plus identical embedded
manifest, all4,223 candidate paths and all4,025 distinct Git objects (101,741,404
bytes) with Git SHA1 and content SHA256. These are same-authoring-session technical
reviews, not outside review or owner acceptance of earlier E findings.

JSON195,453bytes/SHA256
a53098b84a4b7e824f180fe96377424a50105bedccffef04d7054ad1ea73bf19;
archive2,325,538bytes/SHA256
bc31df58afcea0401e38517c4883326dd32fa49ce88973434ff62ffe8ed3dc77.

## Behavior and public API

Four native Q writers and eight terminal-fiber cleanup callers use exactly the
committing command's logical occurrence time. Later writes preserve it, including
an already-Q legacy null and the confirmed Released tombstone. Q diagnostics use
the persisted field; non-Q diagnostics return null. No ownership, capacity,
confirmation, dispatch or fencing decision depends on this metadata.

Runtime.Protocol gains one nullable DateTimeOffset init property,
DurableOwnedObligationState.LeaseQuarantinedAt, omitted when null by property-local
JsonIgnore. Envelope format2/content type and SQL schemas remain the same. This
is an additive public API and observable conformance repair, not tests alone.

## Actual evidence and review corrections

All thirty management rows passed (ten schedules per provider). Modern child
entry is W8 at00:00:30; parent W13 at00:05:30 preserves the first time. Each actual
old source-generated serializer rewrites a new native Q payload dropping only
the timestamp. Its EXACT output is committed as W9, then parent W14 and existing/
cold public readers retain unknown time. Explicit-null is a separately labelled
controlled wire shape. Body executes once and returns; merge/AfterMerge each once,
rival0/live0, original full tickets/G6 unchanged. Cold roots are fresh DI/aggregate
instances over native storage, not a new OS process. Workflow timeout is handled
at00:02 after its00:01 deadline; the stored timestamp matches the00:02 native event.

The independent current reader accepts genuine pre-member-created Q bytes and
actual old-rewritten new bytes, preserves unknown on write, and retains exact
seven-digit ticks/offset in new-to-new roundtrips. The pinned old protocol DLL is
b706284ae232c20b7e4f5c398bde2ecea21c8985436b4c2c6e742f6cf5040daf,
MVID f7355056-298b-4d63-8f64-ab9407eda5c0, with the member reflected absent.

Original unchanged pre-member R05 native95 and R06 native33 passed and remain in
the packet before timestamp-aware oracle changes. Final successors repeat the
exact95/33 identities/all sixteen counters, including actual provider/process
cuts. New Q comparisons require an independent successful native entry witness;
already-Q comparisons preserve original null/value. Every other whole-obligation
field remains exact, and tombstones retain the independently observed timestamp.
The fixture-authored TerminalWinner Q shares its explicit commandAt. Cleanup
releases physical return gates before joining and only checks post-cut counters
after that cut was reached.

Eight actual source faults each fail at their named native assertion between two
passing flanks: projection time, each of four omitted writer stamps, parent reset,
invented legacy time and dropped wire field. All patches reverse-check and all
source bytes restore exactly. No survivor, timeout or compile-error kill credit.
After restoration/full Release, four R05 controllers and six R06 controllers were
revalidated against actual live assemblies. R05 records four kills and joined
external actors; R06 records four kills/two live winners/eighteen successful worker
XMLs, with their distinct provider/process assumptions retained.

Release has0 warnings/errors. Twelve fresh final packages contain the exact final
live DLL bytes and their package API guard passes its single exact identity/all
sixteen counters. The sole approved API baseline delta is the nullable init property.
The FIRST twelve-assembly API capture and final feed are distinct stages:
Durable.Hosting was70791092a1e56e5c48d7663edbab5f8a07df7c98d85fd7b9060fb4f27b10697b
in that capture, and728095b150839e75c67d2f3f67264b64fb0ba3c2b4a18c85c318e240b47e78ae
in the final build/feed. Their public surfaces match; the other eleven first-capture
hashes match final live/feed. The final exact package API guard/content checks bind
the FINAL feed independently. No claim equates all twelve first-capture binaries
with the final feed.

No new ordering model is needed for this observational field. Unknown legacy
meter groups currently emit zero age; these rows qualify public queries, not a
meter/exporter or physical database commit clock. No full R07/current registry,
Infrastructure guard/spec/model, later HEAD, installed or hosted CI credit follows.
Continue automatically to the remaining current-state cases, then the combined
R07 source freeze/36 inherited profiles/full local checks and final R08 gates.
