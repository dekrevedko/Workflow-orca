# Independent Astra review of E00 and the E01 design

**Approved on 2026-11-27 by Astra 6.2 (`gpt-6.2-astra`).** E00 is complete.
The E01 election and publication design is ready for implementation. Its TLC
searches, C# schedule additions and runtime qualification remain pending.

## Reviewed artifacts

The integrated source revision was `2c45c9b1aa6c17f3864e0569c212406a13cc0106`
on `codex/ephemeral-tla-coverage-plan`, including master
`a8c89472d3f87c550b8489eebdb546d29893562b`. The SHA-256 digests below
identify the final working files reviewed against that revision.

| File | SHA-256 |
|---|---|
| [E00 inventory](../../verification/tla/ephemeral-coverage/E00-coverage-inventory.md) | `eb6fa1b804bb31b056a5885ab59566571279c1d9ab62c924427d603525318d35` |
| [E01 design](../../verification/tla/ephemeral-coverage/E01-attempt-election-test-design.md) | `f16aa371cfc12bf8e354be64092bef96c7ebc05c5d0fb8750f36ec9426462d24` |
| [Evidence manifest](../../verification/tla/ephemeral-coverage/E00-baseline.json) | `99937203c600d6c50def360a315419ecd0626436d62d6be2dac18d4b52175c2c` |
| [Area ledger](../implementation/tla-verification-coverage-plan-2026-11-27.md) | `c297d5e251d2eac665821cc2ede6023fbef66f6d1c62e9afa9d5d6856918e832` |

## Evidence checked independently

I recomputed the SHA-256 digest and byte count of all 14 local evidence files.
The initial ephemeral TRX contains 477 distinct passing results. All 125 credited
ephemeral display names match executed rows, including all 16 deadline-election
rows. The initial and post-merge Guards TRX files each contain the same 44
distinct passing scenario names. Each run has zero failures and zero skips.
The Core evidence covers compilation and discovery.

I compared all six component tree IDs in the manifest against Git at the initial
test revision and the merge. The ephemeral engine, Core, Abstractions, ephemeral
and Core unit projects, and behavior scenario library have matching trees. The
post-merge Guards run covers the updated guard inputs. Historical wait-ownership
qualification covers its two literal observers at the published finite bounds.
Current-source correspondence remains an E06 task.

## Findings resolved

- Existing tests establish an early result surviving delayed wrapper completion
  and an elected timeout surviving wrapper failure during the hook. The design
  adds an equality check with the timer suppressed, observable child result
  markers, and checks for the precise timeout cause after a late return or throw.
- The specification for the model's independent oracle uses the first decisive
  gate visit. It admits an early timer that leaves the race open and distinguishes
  a result one tick before the deadline from one observed at equality. The proposed
  mutations exercise both incorrect decisions, winner replacement, premature
  wrapper failure, unauthorized publication and repeated timeout dispatch.
- The hook, notification and physical-wrapper order matches the winner's source
  path. The planned C# checks cover backward UTC and timer rearming. Those additions
  have not run. The model uses ordered
  clock regions and checks safety, allowing externally blocked work to remain pending.
- The inventory assigns public join coverage to the supported policies, identifies
  the sampled completion orders, and credits each behavior scenario by the mode
  its body actually drives. The resource-grant failure test exercises an exception
  in resumed business code. Infrastructure failure and the grant-to-terminal race
  remain separate E04 questions.

The previous Sol verdict applies to its original planning draft. The owner selected
Astra for the current review and subsequent case reviews. The next evidence-bearing
step is E01 implementation and independent review of its actual searches and runtime
schedules.
