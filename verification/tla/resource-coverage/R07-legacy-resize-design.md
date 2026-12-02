# R07 legacy resize: tests-first compatibility gate

Entry d3139cde; master9131 integrated. Add LegacyResizeReplay, one schedule
per selected native provider (three identities). No production repair is approved
by this tests-only gate. Deployment preference for unrecoverable old responses is
pending; do not treat silence or a technical review as owner acceptance.

## Historical writer and native baseline

Build clean historical commit c869b408429773b4b6ecf8d1d3273a2ac5115b75
with SDK10.0.403, recording source blobs, compiler output and assembly SHA256/MVID.
Its actual Hosting management object writes its private old envelope/operation
records through the selected current native provider. A collectible load context
isolates that Hosting assembly; public provider/management DTO contracts are
shared with the current test process. This qualifies the actual old Hosting
serializer/algorithm, not a full old deployment or rolling upgrade.
Old management interfaces and options also belong to isolated Hosting: construct
them there and invoke ResizeAsync reflectively, awaiting the shared Runtime.Protocol
ValueTask result. Do not cast an old Hosting interface to its current counterpart.
Retain the loaded old Hosting/Engine identities and the shared contract identities.
Qualification requires ORCA_R07_OLD_RESIZE_HOSTING_PATH and rejects a missing
old-binary provenance marker. Ordinary test runs without that variable may use an
explicitly labelled controlled old-shape overlay; it receives no old-binary credit.

Use distinct native partitions for each branch. Seed an unscoped Y2 held ticket
with a future unmarked review deadline and a queued Y waiter. Call actual old
Resize(A,Y,1), capture its complete Applied and committed bytes, and assert its
binding genuinely lacks Snapshot. Its historical oldest deadline is null even
though current Get must show the future held deadline. No protected body runs.

First preserve the existing Hosting legacy immediate-replay/corrupt-receipt test
passing unchanged. For the new baseline, collect outcomes before assertions:
immediate current replay must equal the actual old Applied; after actual old B
changes Y to3 it must never return A capacity paired with B's snapshot. Validate
all response fields and exact native heads, tickets, waiter and audit identities.
Expected-red collection may continue to capture every subcase but must terminate
with the exact named violation, not silently pass or count an empty case.

## Proposed narrow repair, separate approval required

Modern stored Snapshot always wins and remains byte/field faithful after later
changes. Changed-intent Conflict uses known binding facts, with no mutation.
An actual current write after old A naturally re-emits its absent Snapshot as
explicit null. Include this mixed-writer branch, preserving current reads, fresh
IDs and Conflict; do not globally reject a null-containing legacy partition.
Missing historical responses can be reconstructed only when the SAME validated
latest envelope says Operation=pool-resized, A is the last GLOBAL resize binding,
the resized pool still has A's capacity, and Snapshot was genuinely absent (an
explicit null is not historical absence). Use the historical marked-only minimum
deadline algorithm, not the repaired current snapshot algorithm. Under the intact
selected-writer assumption this is the exact poststate returned by that writer.
Do not claim arbitrary corruption can be distinguished from an old missing field.

Every old successful resize appended globally and returned that full poststate;
every other native mutation changed Operation. Thus a later same-capacity resize
on another pool also invalidates this proof; a non-resize write invalidates it
even when A remains the last resize. Metadata must come from the same native read,
never a second head or full-history reconstruction. Reads perform no migration.

For a missing, unprovable original response, propose a precise nonmutating
InvalidOperationException explaining that the original legacy response is
unavailable. Current reads, fresh IDs and known changed-intent Conflict continue.
This compatibility outcome awaits the owner's pending preference and a concrete
reviewed successor contract/release note before production implementation.

## Full tests and reachable controls after the baseline

Independent partitions cover actual old A immediate replay with future-unmarked
deadline; A then B on the same pool; A then equal-capacity B on another pool;
A then real non-resize ticket marking while A stays last; explicit-null and
malformed modern receipt overlays honestly labelled controlled corruption; and
modern saved A replay after B. Preserve exact Conflict facts in old cases and
current Get/new-ID operation availability on unrecoverable old heads. Cold and
already-initialized managers read only latest; capture their actual read provenance
and zero append/history attempts during replay/conflict/failure. Native audit and
checkpoint/author-counter frames are unchanged by these calls.

Controls target fallback-to-current, omitted Operation proof, pool-local rather
than global last binding, historical deadline replaced by current algorithm,
explicit null accepted as absent, and modern saved response recomputed. Qualify
only executed named failures bracketed by passing native runs; compilation errors,
timeouts and fixture errors receive no kill credit. Reuse R02resize21 and
R06confirmation15 at the combined freeze: this introduces no ownership or ordering
protocol. Full R07/current pins/packages and R08 final-head hosted gates stay open.
Old B does not promote queued waiters on an upward resize; bind its observed state
to the old implementation, keeping modern promotion semantics in separate branches.
