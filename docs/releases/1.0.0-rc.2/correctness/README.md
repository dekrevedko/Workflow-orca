# Combined RC2 archive 6d444cb5

**Held for a serialization defect.** The [hosted build](https://github.com/dekrevedko/Workflow-orca/actions/runs/50498459094)
passed its automated checks. A subsequent standalone consumer restored
nine packages by checksum from the [archive](build.json) and reproduced
a false same-key match. A derived invoice inherits a private field marked
`[JsonInclude]`. Its nested price has an unannotated public field `Cents`.
The serializer included the private member but the declared-type checker
never visited its type. The first invoice returned 0 instead of 125 and a
second invoice for 900 reused its instance. The [initial integration map](integration.json)
covers all 41 reports but missed this variant of #114.

A second follow-up on the same source found that closing an idle PostgreSQL
lock session could cause the next unrelated start to throw. The accepted
key remained recoverable. That case differs from losing a session during
active work, when attempting to regain authority silently would be unsafe.

## Evidence retained

- [Native and managed consumers](native.json) passed 392 cases. The
  [test reports](trx.json) include 96 passing integration cases. Eight
  additional rows were not executed and receive no credit.
- [PostgreSQL qualification](postgresql.json) covered three trials on
  each hosted OS including one hour of sustained work per OS. Local
  [short trials](short.jsonl), [20 worker losses](worker-loss.jsonl),
  [operator recovery](operator-drills.jsonl) and [loopback deliveries](local-alerts.json)
  passed. The local drills do not certify any actual deployment.
- [Load trials](load.json) reached 16 concurrent invoices on all three
  engines and returned to one. These are measurements of this archive.
- The first restart probe still expected a public failure on a waiting
  workflow. The revised check found the same `SFE-LIMIT-010` in the park
  event and operator projection in five cases. Each had a null public
  failure, zero failed retries and successful cancellation after restart.

See the [design review](../claims/architecture-review.md) for the scope of
the fixes and remaining compatibility constraints.
