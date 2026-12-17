# OrcaCore changelog

## 1.0.0 â€” unreleased

[Draft release scope](docs/release-1.0.0-draft.md) Â· [Qualification and promotion](eng/stable/README.md)

- Re-arm an early one-shot ephemeral timer and reduce the cost of reading
  PostgreSQL governance state while retaining older encodings.
- Hold promotion after the [rebuilt RC2 campaign](docs/releases/1.0.0-rc.2/hosted/README.md).
  Ephemeral passed twelve hours. Eight PostgreSQL windows missed load limits
  and restore through drain took 61.97 seconds against the 60-second limit.

## [1.0.0-rc.1](https://github.com/dekrevedko/Workflow-orca/releases/tag/v1.0.0-rc.1) â€” 2026-12-14

- Fixed a durable wait race reproduced with two hosts.
- Reduced PostgreSQL governance storage with shared rows. Use a fresh schema
  and follow the [cutover and rollback instructions](docs/migration-to-1.0.md).
- Recorded the [supported API and compatibility boundaries](docs/releases/1.0.0-rc.1/compatibility.md),
  [engine verification](docs/releases/1.0.0-rc.1/verification.md) and
  [package and recovery results](docs/releases/1.0.0-rc.1/README.md).

## [0.1.0-preview.4](docs/releases/0.1.0-preview.4/release-notes.md) â€” 2026-12-05

See the [release history](docs/github-publishing-status.md) for earlier previews.
