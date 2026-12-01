# R06 reviewed implementation amendment

The initial eight-source candidate was not approved or committed. Three Astra6.2
peers required live-Q mismatch retention, complete immutable ticket timestamps,
and decisive captured-W/retry evidence. R06-implementation-notes.md describes that
superseded candidate; this file and the new source freeze describe its successor.

The live path was reproduced before repair on all three actual providers. Each
native invocation has one executed/failed row, all other non-total counters zero,
native1 and exact `R06.LiveMismatchKeepsQuarantine` from RunLiveConfirmationAsync.
Archive R06-live-baseline-evidence.zip SHA256
`2eed5e99d93ded1e9036d5ddae3e889407ff995a2ecebe731945f6634ecdadfd`
retains raw native cuts and the twelve exact C# input files. A real failed child
has physically joined, its parent is still live, its original G group is intact,
and a native Q checkpoint is held before parent merge. Real G confirmation then
transfers the complete X+Y group; only the selected receipt lookup is X-only.
The previous reconciler commits LeaseLost plus a derived step failure.

The bounded repair leaves an already detached Q record untouched when a present
receipt is rejected and continues the finite reconciliation scan. It does not
park healthy parent work. Native successor assertions require that parent work
completes once, the child stays Q with no accepted ID or new step failure, no
duplicate child dispatch/release or G drift occurs, and restored full evidence
repairs Q through the public facade. Missing-receipt and active-owner loss paths
are unchanged. This ninth schedule adds three rows, bringing new provider rows
to27; the six SQL process controllers remain separate (33 total rows).

Receipt identity now includes AcquiredAt and ExpiresAt, matching the selected
governance predicate. Fourteen malformed one-field/member views are individually
recorded, with null-to-non-null expiry and changed acquisition time added. Only
ReviewMarked remains mutable, and a real one-pool review mark is the positive.

The race independently observes the winning G version and compares actual G
Conflict.ActualVersion. Native W failure's code/message must equal the expected-
version conflict against the independently committed sentinel head. The sentinel
also changes unrelated application checkpoint state to314159; retry must retain
it along with its event, full group and winning confirmation ID.

Captured-W authority probes now reject a valid acquisition appearing only after
the observed W prefix, and accept a valid original despite a conflicting future
suffix. Separate resolver proof-data subcases hold observed/final generation1,
reject a matching original only in generation0, then retain that earlier group
and require the exact distinct generation1 group after its lifecycle marker.
Those synthetic resolver observations do not claim native ContinueAsNew execution
or mutate native CP/G. Astra inventory approved that explicit qualification limit.

Process artifacts additionally name the exact assembly path and engine/test DLL
SHA256 for each joined/killed worker. All four killed winners and two live winners
remain distinguished from surviving verifier/legacy-worker XML credit.

Development successor: initial27 provider rows pass. The final twelve-source
amendment freeze includes strengthened generation assertions and process binary
identity; a fresh27/6/Release run is active. Full clean-source15profile/control/
regression/metadata/package/Infrastructure/spec and final R08 hosted gates remain
open. No prior development approval or result qualifies those gates.
