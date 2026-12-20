# Durable runtime inventories and source controls

The [D01–D06 jobs](../../../../.github/workflows/durable-protocols.yml) retain the six reviewed project and filter registries and all 19 historical `expected-*.json` files from `4224315b`. This includes D04's separate eight-row process inventory. [The resolver](../../../../verification/tla/durable-coverage/probes/ownership_inventory.py) verifies their LF-normalized SHA-256 values against the [ownership successor](../../../../verification/tla/durable-coverage/probes/ownership-source-successor.json). Its pinned SHA-256 is `1b1f16a31bd6845d93132b24103656953bcfa01388ae37566148518c33803dea`. Each of 19 replacements requires both its historical digest and the reviewed current bytes. Eight provider fixtures also pin `InstanceOwnerTests.cs` for owner expiry and fixture appends. The control runner verifies sources in the isolated target checkout. Files with LF and CRLF endings share the reviewed digest. The execution receipt also records the raw fixture hash from that checkout.

A separate tamper check loaded all 19 inventories, then changed one input at a time in a disposable copy. All 93 changes were rejected. They comprised one altered test name in each of 19 inventories, six filter changes, 59 distinct source inputs, eight per-fixture helper checks and one modified successor manifest. All 19 inventories passed again after restoration. The native runners still require exact row identities, counts, successful outcomes and zero extras. The pins cover the listed fixtures and source dependencies. They do not claim a complete build dependency graph.

## Exact runtime checks

The PowerShell runners built Release binaries with SDK 10.0.403 and checked native TRX results. The revision and SHA-256 in each row identify the applicable checkout and generated `qualification.json`.

| Job | Revision | Passed | Qualification SHA-256 |
| --- | --- | --- | --- |
| D01 | `c32998ab` | 51 resume + 4 legacy JSON | `5f3dbd308ac7f3147806433ed9c91354f69d82929d3de4fd0f3bca7e6c979a86` |
| D02 | `c32998ab` | 6 + 6 + 6 handoff and timer + 30 recovery | `30d4dc02c3512d9428c031e9888092d519855e1b61dbe3c46cc277d1ef1c7944` |
| D03 | `a4c7344e` | 26 + 20 + 20 continuation + 30 recovery | `fd5cab5c89f120ac4dbb6ddaffd021aa6abe7bac63811d1afa3ec46e02e76c1d` |
| D04 | `c32998ab` | 30 step outcome | `d9dff7664df145e609a59bea5b1034d1f19ac5e2c667503ae8d103a30aaf9502` |
| D05 | `f138eac2` | 24 durable + 4 + 4 providers + 1 dispatcher | `04ccd7023ebf2dc1f235e51b1c53eef2bed446fd637d24d19cc7a2d977e7d023` |
| D06 | `c32998ab` | 17 hosting + 47 durable + 2 bridge | `c057045415aa5a305707e68a45ecadf5097c4cfc6a5298385c8d7f8f9df46982` |

All 328 selected rows passed. D02 and D03 repeated the same 30 recovery rows. The D05 runner originally repeated a result key, which prevented PowerShell from parsing the script. The D05 row records the corrected run from `f138eac2`.

The separate [D04 process runner](../../../../verification/tla/durable-coverage/probes/D04/RunProcessQualification.py) on `c32998ab` passed all eight cases. Each provider ran both acknowledgement outcomes with one and two attempts. Each case killed a seed process and recovered with a different PID while the database stayed up. Both providers recovered state 10 on exhausted failure, state 22 after the second attempt and state 11 for either lost acknowledgement. Its `qualification.json` SHA-256 was `02bc307fa5fb247870000c2a2c0804568bbabd2884eddf7c84f318425b3f3952`.

## Source-removal checks

The 40 controls produced 135 intended failures and 374 adjacent passes. Each negative run requires the named assertion, the exact failing schedules and passing neighboring schedules. Each mutation has a nonempty Git patch that reverse-checks against the executed code. Positive rows are checked before any mutation and after byte restoration. Counts in the middle columns sum repeated executions of the selected negative subsets.

| Job | Product checkout | Controls | Intended failures | Adjacent passes | Positive before and after | Qualification SHA-256 |
| --- | --- | ---: | ---: | ---: | ---: | --- |
| D01 | `bd290d46` | 8 | 62 | 86 | 51/51 each | `18df77596768f6bfe4e7f708090ccf0f7648922da91fb338fcdf6889a5640c2b` |
| D02 | `bd290d46` | 3 | 6 | 12 | 6/6 each | `65f8f1c97062228f6d09d3595d6e4f2a0ea7f0f0683079347ca18ef4497b719c` |
| D03 | `a4c7344e` | 7 | 13 | 151 | 26/26 each | `83bb1d50bb1487f4fd2a2c87ca5f26bcb42e2c066f6a5df9c060492d16c7a7fa` |
| D04 | `bd290d46` | 9 | 16 | 20 | 30/30 each | `9c5953006cb2ea060e58e6d0c2bc1602ce029606f5351747b45381f07c2941cb` |
| D05 | `c32998ab` | 4 | 9 | 41 | 33/33 each | `d79817dc5349d68953a4262a4e606c8d5a27f6889e1db6c306b783d2659af525` |
| D06 | `bd290d46` | 9 | 29 | 64 | 66/66 each | `b79815a257ff2ad35e44c8d26cb0227eb010e751f6a7369929136d51be3fe1ed` |

Each control driver ran against a separate clean checkout. The product files in `src/` were identical across those checkouts. The D01, D02 and D04 drivers are recorded in `f138eac2`, D03 and D06 in `23fa8f3b`, and D05 in `a4151325`. The D01 runtime includes four legacy PostgreSQL JSON checks in addition to the 51 in-process controls. Its timer cases now exercise exact claim completion through the provider clock. D01 pins its own test files. D04 and D06 pin the shared `DurableTestProvider.cs` helper.

- D02's old aggregate mutation passed all six tests because the processor now rejects retired timer IDs before dispatch. The replacement corrupts that rejection alone. Exactly three reused-key rows fail at `[D02.timer.occurrence]`. The match-continuation and no-match controls remain separate.
- D03 checks failure adoption, observation ownership, stale counts, the live-attempt gate, suffix validation and failure-cursor reset. The two isolated suffix changes additionally passed 26/26 each. The combined loss of suffix validation and reloading exposed the intended assertion. See the [D03 controls](../../../../verification/tla/durable-coverage/probes/D03/RunSourceControls.py) and [mutation review](mutation-review.md).
- D04 keeps nine controls. It separates initial arming from early rearming on their shared notification path, targets the physical slot retention on the timeout branch, and removes both checks preventing re-election before publication. The pre-capture observation, exact boundary, cancellation, token and cleanup checks retain their named failure sets.
- D05 tests full-tail classification, publication causation, PostgreSQL claim identity and in-memory recovery identity.
- D06 tests removal of the prepared-claim fence alone, then removal of the two earlier stop checks together with that fence. It also covers lifecycle atomicity, failure context, fact index, poison fallback and supplied detail, terminal inbox cleanup and cancellation settlement.
