# Independent review of E01 attempt deadline election

**Approved on 2026-11-27 by Astra 6.2 (`gpt-6.2-astra`). E01 is complete within its declared finite safety bounds.** The first decisive gate visit fixes the outcome in the model. The compiled schedules confirm exact-deadline timeout, preservation of the selected cause, and publication of a timely business marker through root, branch, and item paths.

The tested implementation commit is `bbdfae5a98e9f5dcaa97864efd336d1bab38df03`, tree `000b207e8c3eeef8d0471c49213aa2b5e2f02f22`. It includes master `a8c89472d3f87c550b8489eebdb546d29893562b`. The final runner recorded the SHA-256 of an empty tracked diff. The closeout adds retained evidence and updates documentation, status, and one sentence assigning dispatch-count credit. The inventory and guard changes are in the tested commit.

## Source correspondence and resolved findings

- I traced the timer, business observer and wrapper fallback through `StepAttemptDecision`, the physical wrapper through `EphemeralInstanceLifetime`, and the result/timeout branches through `InMemoryExecutionStateAdapter`. The model's oracle reads the first decisive raw visit independently of the implementation winner. A timely result still needs physical completion before the adapter can commit its marker.
- Earlier traces allowed a business throw to elect its own deadline in the timer-first witness, and a wrapper-bypass mutation to be detected only on a later timer visit. The final late-throw trace elects on the timer before the throw. The bypass now fails at fallback while the synchronous timer hook is active. The repeated-dispatch mutation fails on its second dispatch. The four hook-gap witnesses record physical completion and fallback during the entered hook.
- The final timer rearm requires an observed remaining interval. The contract checks the authorization of a consumer verdict, the marker for a consumed success, and return of the publishing timeout elector's hook. The C# converse schedule holds a business elector's own timeout hook and observes both its physical task and consumer still pending.

## Evidence checked

| Check | Independent verification |
|---|---|
| TLC | I checked the copied module and configuration inputs for all 17 profiles and read every retained counterexample. Safety exhausted 7,530 generated and 3,514 distinct states with zero queued. All ten witnesses reached their named cuts. All six mutations violated their named invariant on the intended transition. |
| Compiled runtime schedules | The full Release TRX contains 542 distinct passing rows. All 87 credited names match the archive, including 81 election rows and six settlement rows. The 54-row timer-suppressed matrix exercises all three paths, three clock positions, three business outcomes and two completion modes. |
| C# negative controls | The isolated strict-greater expiry change failed exactly 18 equality rows. Six exposed unexpected success and twelve exposed the original business failure in place of timeout. All 36 adjacent controls passed. Removing the wrapper election guard made both held-hook rows complete prematurely. I checked the failure diagnostics, single-source replacements and test input hashes. |
| Accounting and guards | All 20 selected guards passed. The inventory gains one file and six test declarations. The active and physical totals agree with the Task 7.20 note. The two appended historical-review catalog entries match their normalized lengths and hashes. The retired-declaration ledger and fixed baseline retain their prior contents. |
| Portable evidence | I checked the runner's 698 source-manifest paths and reopened the 272,488-byte archive. Its SHA-256, entry inventory, and the lengths and SHA-256 digests of all 80 entries agree with the manifest. The archived runner results and TRXs reproduce the reported classifications and credited display names. |

## Qualification limits

The model covers one occurrence and attempt, with mutually exclusive business and pre-observation wrapper paths, three ordered UTC regions, and at most one early and one due timer invocation. The physical-wrapper and notification boundaries are explicit. The consumer action combines the helper verdict with the adapter's authorized publication. The backwards-UTC rearm check runs against C# with independent clock and timer control. Qualification covers local safety checks. Liveness, unbounded interleavings, retry/capacity conservation, host quiescence and hosted CI remain outside E01.

## Reviewed closeout artifacts

| Artifact | SHA-256 |
|---|---|
| [Case report](E01-implementation-evidence.md) | `9DF7087317C3F06B5852EA3FF16E2A6BA42849AA24EE3F5AD1573AF8D3D76BB4` |
| [Evidence manifest](E01-evidence.json) | `5EA3FEDF692B53A5AD8DAA3A137696C6626C5519795ED639D1511FC96A1536C1` |
| [Qualification archive](evidence/2026-11-27-E01.zip) | `FF84184EFB1AE59B230CDF3AE89B596317AAD9963E8ABA2013E254C209A7D96E` |
| [Source and test crosswalk](../ephemeral-attempt-election/crosswalk.md) | `2A160DAF331A984A4685C692F6ACC6DBB0E9C66949FB6CA582CDF54FD7815B2E` |
| [Test design](E01-attempt-election-test-design.md) | `4E4A5869803E46597201F5D97ECA67E0CF86D7B11C618481DF46F8556302472A` |
| [Coverage ledger](../../../docs/implementation/tla-verification-coverage-plan-2026-11-27.md) | `44C78CDBD82304AD8C1A4745392A6A78CCAD81382C6251ACD690D533D3AF9F9C` |
