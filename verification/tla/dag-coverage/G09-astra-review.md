# G09 review and qualification handoff

The reviewed implementation is `9b851665d76d3a47fcd178019d67db1b41eea9d3`.
The approved prospective design remains `G09-created-at-design.md`; its historical
status describes the design gate, not current execution. Implementation source
hashes and its scoped review are in `G09-implementation-inputs.json` and
`G09-implementation-review.md`.

Commissioned Astra 6.2 technical peers reviewed the design, recovery implementation,
native provider evidence, legacy fixture amendment, wire handoff, API/package
candidate and live bookkeeping. These are same-authoring-session reviews, not
outside-author approval. There is no new OpenSpec business requirement, SQL DDL,
envelope version or provider-port method. The additive public budget is exactly
two nullable init properties on WorkflowRuntimeCheckpointState.

Prepared-source verification:

- Release solution build: zero warnings/errors. Full Durable: 319/319, including
  44 focused recovery cases. Three-provider selection: 4/3/3 rows, comprising 18
  cold lifecycle schedules and four complete runtime-state round trips. Another
  four old-JSON cases use actual PostgreSQL source-generated metadata.
- All 329 exact guards pass, including ordinary noncapture API and source/feed
  checks after packing all twelve current Release packages. The reviewed TRX is
  `f4aeb0639aceb89491a3efc00cb31c10822e531e1d154dac72ef630c8d24a3c1`.
- Both source faults fail the intended assertions with passing restored flanks.
  Two real note-guard helper processes accept live/historical inputs; three reject
  rollback, unrelated edits and a damaged separately pinned G09 manifest. These
  helper processes are evidence controls, not additional xUnit test rows.
- The actual current writer -> archived old package DTO reader -> current native
  recovery handoff drops only the new dates and preserves continuation sentinels.
  Exact ticks/offsets survive recovery; the winning raw projection keeps origin.
  Its separate-store and serializer limits remain explicit in G09-evidence.json.
- Source inventory: 593 files/2,047 declarations; 437 active/1,359 declarations.
  All retired/historical/relocation data remains unchanged. All 477 resource and
  176 Durable live pin fields resolve. Only literal pin values change in affected
  current wrappers; earlier executed E/D/R/G receipts retain their original SHAs.
- The live G07 successor adds 54 identities without removing earlier names:
  704 ordinary, 329 guards and 20 explicit = 1,053; the 47 model profiles retain
  their existing normal/mutation/witness roles. The registry byte SHA is
  `c85455b0d91dd16d31ff15130689889780aad47c04901a733d7df6c01b7506fc`.
- G06 release-note evidence remains byte-exact. The separately pinned G09
  insertion reverses to its exact 9b851665 predecessor before the unchanged G06
  projection. Strict current validation rejects rolling back to naked G06 notes.

The compact development packet is `G09-development-evidence.zip`, SHA
`27feb83ed50878a9141818c0a72a286f1204a2cd66fd59fb50c23b051d7e22a3`,
1,120,297 bytes/124 members. Its manifest binds each payload, fifteen implementation
inputs and thirty prepared bookkeeping inputs. It includes its packager source.
The eleven local suite TRXs retain exact rows/counters, but their original native
process-exit records are not retained: expectedNativeExitFromTrx is explicitly
an expectation. Separate source-control, note-control and wire receipts retain
direct native PID/exit evidence. Failed diagnostic attempts are not passing credit.

The next checkpoint must be clean, synchronized with master, pushed on the same
branch/PR62, and receive its own applicable hosted matrix. Inspect the seven
owning artifacts and collateral R08 evidence at that exact head, including actual
source/command/native-exit binding. The final read-only attestation belongs in PR62
and ignored evidence, outside its own source commit. Earlier 96914199 CI remains
historical and supplies no final-head credit for this fix. Do not merge or release.

Recovery limits remain unchanged: legacy checkpoints require retained history;
complete modern pairs use the ordinary checkpoint-plus-suffix path. A winning
projection write heals drift; old terminal summaries with no later write are not
bulk-migrated. No unbounded correctness theorem or full old-host restart is claimed.
