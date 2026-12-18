# OrcaCore 1.0.0 release notes â€” draft

**Draft, not a release announcement.** `1.0.0-rc.1` is the published prerelease. Stable `1.0.0` is not yet published and no stable package bytes, tag, release date or deployment support claim are established by this draft. There are no external users yet.

The [unpublished RC2 recovery rebuild](releases/1.0.0-rc.2/recovery/README.md)
passed both twelve-hour runs under the same limits as the
[earlier attempt](releases/1.0.0-rc.2/hosted/README.md). The stable build
still needs independent qualification and publication approval.

## Planned release scope

OrcaCore provides typed in-process workflows, durable workflows and typed DAGs for .NET 10. The initial durable target is PostgreSQL 17; in-memory storage is for development and tests, and SQL Server remains experimental. The bounded ephemeral native recipe covers the documented JIT, trimming and AOT configurations. Durable and DAG qualification uses JIT. See [compatibility and measured limits](releases/1.0.0-rc.1/compatibility.md).

The published [RC1 record](releases/1.0.0-rc.1/README.md) identifies the optimized package source, exact hashes and library qualification. That evidence belongs to RC1. Any stable release needs its own exact package, source and qualification evidence and a separate publication decision.

## Before a stable release

- Review the final 1.0 API and package compatibility, release notes, migration instructions and reproducible installation examples against the actual stable target.
- Qualify the exact stable package set and review its recorded outcomes. Do not infer stable-package results from RC1.
- Keep actual deployment access, alert delivery, backup/restore and failover checks with the deployment owner. The local RC1 alert drill is a loopback reference fixture, not a staging or production notification service.
- Document any remaining limits, obtain the required independent review and owner decisions, then separately authorize publication.

For an existing prerelease store, follow the [migration and rollback guidance](migration-to-1.0.md). No automatic preview-store migration, mixed-version writer compatibility or cross-version restore is claimed.
