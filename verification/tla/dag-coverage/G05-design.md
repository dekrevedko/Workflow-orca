# G05 — addressed observation and recipient replacement

Design gate, based on `d13c7470` plus the frozen G04 candidate. Master
`90dbb335` was fetched on 2026-12-05 and is integrated. Astra review is required
before implementing this schedule. This is provider-contract coverage, not a
promise that the public facade reuses randomly generated subscription IDs.

Existing first-usable-wake tests cover cursor/append/ack serialization, payload
and attempt retention, rollback, capacity and cleanup independently. Re-execute
their exact compiled rows on all three providers. Public terminal subscribe/
recheck and denied-observer shared-read tests remain separate runtime flanks.
The addressed-observer process-death controller is separate from this native
provider schedule. No additional finite model is justified by this inventory.

## Missing composition

Use one run with enough independent admissions for versions 2, 3 and 4. Keep
two native store instances where the provider supports that boundary, and the
actual provider test clock. A and B denote different recipient boot identities.

1. Subscribe A at V1; append V2 and claim A's addressed wake. Verify run,
   subscription, recipient and serialized version rather than claiming an
   unaddressed progression hint as A's wake.
2. B attempts the same subscription ID/run with a different recipient while A's
   row is retained. Require the native identity-conflict exception.
3. Unsubscribe A while its claim is live. Prune must retain the row/wake and B
   must still be rejected. Observe the actual claimed state and pressure.
4. Advance the native test clock past the claim expiry. Prune removes A's
   registration and wake. Require missing old outbox state before B registers.
5. Register B with the same ID at authoritative V2. Append V3, claim B's wake,
   and bind its actual payload, recipient, state and dispatch attempt.
6. Deliver late A unsubscribe plus stale Mark/Release/Poison calls on A's old
   record/attempt. All stale acknowledgements return false. B's registration
   stays active and its wake remains claimed with the same payload/attempt.
7. Settle B's actual wake, append V4 and receive a fresh B-addressed wake. This
   proves continued registration rather than merely retention of a claim.
8. Parent version/tail do not change during reads, prune or stale cleanup;
   child-start business work survives. Read the authoritative persisted head.

Execute one new identity per provider: InMemory, PostgreSQL and SQL Server.
PostgreSQL is the production relational target; SQL Server is experimental.
No global monotonic attempt claim across distinct outbox IDs, arbitrary purge
ABA claim, physical exclusivity or OS-process restart claim follows from this
schedule. Existing poison cleanup tests remain its retained-poison flank.

## Controls and qualification

For InMemory only, independently omit the recipient match on unsubscribe and
allow prune to remove a live claimed wake. Each source control must fail the
new test for its intended assertion; positive before/after runs must pass.
Restore production bytes after each control and record exact source hashes.
If the native schedule is green, this case makes no runtime change. A failure
requires a narrowed reproduction, reviewed fix and new evidence.

Discover exact names from compiled assemblies, execute explicit relational rows
separately, reject empty/skipped/inconclusive selections, and retain actual
TRX/XML rows and native exits. Reuse sufficient fresh existing tests instead of
adding duplicate scenarios. Full area final-head/hosted qualification remains
G07/G08; this case does not turn old executions into final-source evidence.
