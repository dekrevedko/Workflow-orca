# PostgreSQL recovery evidence

## Scope

The local Release tests used SDK 10.0.403 and PostgreSQL 17 Alpine Testcontainers on the implementation worktree based on `ac5ac72a`. The command below selected 44 tests that all passed in 139 seconds. A follow-up run of the dead-letter, direct-inbox and initialization tests passed all eight after additional review fixes. These samples cover the PostgreSQL implementation. They do not establish release readiness or remote failover behavior.

```powershell
dotnet test tests/OrcaCore.Providers.PostgreSql.Tests/OrcaCore.Providers.PostgreSql.Tests.csproj -c Release --filter "FullyQualifiedName~DeadLetter|FullyQualifiedName~InitializationFaultTests|FullyQualifiedName~Subscription|FullyQualifiedName~DefinitionFanoutInbox|FullyQualifiedName~WorkerSelection|FullyQualifiedName~StartOrDeliverInbox|FullyQualifiedName~DirectInbox|FullyQualifiedName~Maintenance|FullyQualifiedName~Outbox" --logger trx
```

## Evidence by failure mode

- `FailedAuditRollsBackPoisonAndResolutionAcrossIndependentConnections` installs a failing check on new audit writes. Both initial poison and resolution fail inside the provider transaction. Removing the check reveals the original receipt still pending after failed poison and the original episode still open after failed resolution. During another poison, an independent reader sees an empty page and an unchanged inbox while PostgreSQL reports the episode insert waiting for a lock. Two clients race the same resolution request. A third connection recovers the command result after purge. The retained delivery remains poisoned.
- `IndependentDeliveries` checks a combined reply and two recipients, paging, authorization changes, protected inspection, a duplicate redrive across hosts and independent additional poison. An earlier payment consumes the original wait before the redriven payment can run. The latter becomes closure-only instead of reaching the next wait.
- `Publication` checks the durable send marker, release versus retry accounting, transport evidence, stale claims, destination-specific selection and replacement before sending. The provider preserves the attempt counter across all generations. It checks resend safety both while claiming and under the locked attempt before entering the dispatcher.
- `PurgeRace` resolves one publication and races cleanup with a redrive of its sibling. The provider rejects cleanup until dispatch completes. Reopening the provider recovers both command results and both retained episodes.

A final clean build after the missing-alarm check passed the four dead-letter tests in 35 seconds. The rollback fixture retained one command receipt (423 bytes), one episode (944 bytes), and seven episode-linked audit records (2,755 bytes) after purge. These PostgreSQL tuple sizes reflect this one-byte payload and short identifiers. They exclude indexes, page overhead, unrelated query audits, the original inbox record and WAL.

## Schema and operations

The original inbound receipt sequence identifies each delivery. A typed copy retains its binding separately from the shared payload. The historical episode stores a protected snapshot. Query filters and the timestamp/UUID cursor run in PostgreSQL before the bounded page is read. A first page also measures all 24 direction, disposition and reason combinations, including empty groups. A command locks its request key, then the delivery coordinates, then the episode. One transaction persists the decision, audit, receipt and any pending work.

An initial run found that PostgreSQL timestamps truncate sub-microsecond digits included in the original fingerprint. Inbox writes now retain exact UTC occurrence ticks. The native test round-trips an occurrence seven ticks past the epoch. The three migration fault outputs passed the native validation script with 34 tables. The final `001_initial.sql` digest is `60079e48c19b57c0a979e08eaa777f3b0f3e7b3f203d8ccab9ab4eeb6a57878d`. The normalized catalog digest is `a01c662f1c88304180134ce30f7a4252710d36209df82e5b5a0387cd59e87563`.

A fresh schema is required for this unreleased migration. The mismatch guard rejects an older journal without rewriting admitted work. Retain the original store and its incarnation when rolling back. Do not point the prior binary at this schema or replay the original envelope under a new event ID. No migration of a populated production store was exercised.
