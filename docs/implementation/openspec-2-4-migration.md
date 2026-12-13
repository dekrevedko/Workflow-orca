# OpenSpec 2.4 migration

This branch targets OpenSpec 2.4.0, Node 22.20.0 or later and project-local Codex skills.
The prior [compatibility check](recovery-plan-2026-12-12.md) measured master at 461d5ed2.
The migration includes the four proposals at 9c8b60e3 and cancellation synchronization at 911f63a8.

## Reproduce on a clean checkout

Use the pinned CLI in the current shell. This keeps earlier worktrees on their own versions.

```powershell
npm install --prefix .codex-run/openspec-2.4.0 --ignore-scripts --save-exact @fission-ai/openspec@2.4.0
$env:PATH = "$PWD\.codex-run\openspec-2.4.0\node_modules\.bin;$env:PATH"
openspec --version
openspec validate --all --strict
openspec update --dry-run
```

Use [the 2.0 guide](https://openspec.dev/docs/upgrade-to-2) to preserve local edits before
running update. The built-in skill folders are replaced as units. This branch includes
the Codex project skills under .agents/skills. Keep project scope on mixed-version
machines per [the 2.1 guide](https://openspec.dev/docs/upgrade-2-1). In a fresh setup
use `openspec init --scope project --tools codex`. Prefer the named skills over legacy slash commands.

## What changed

The strict validator identified overlong rules, one placeholder purpose and 17 older
MODIFIED blocks missing scenarios introduced later. The structured fiber purpose now
describes compilation, scheduling and joins. In 342 blocks the short rule introduces
a cross-case verification scenario that retains the detailed obligations. All those
constraints apply across the requirement. No implementation behavior changes.

Seventeen historical replacements now carry the whole current requirement. In particular,
the management rule preserves the R07 legacy resize exception. The old semaphore and
malformed-stream examples have successor cases on start reservations and explicit
governance history. Their earlier wording remains available in the predecessor records.
Existing ADDED blocks that are already canonical can still produce archive advisories.
Check each change's synchronization state before archival. Do not reapply historical
deltas over later amendments.

## Review and future maintenance

[The manifest](../../tests/OrcaCore.DeveloperSurface.Guards/Fixtures/openspec-24.json)
binds 81 migrated documents to both their previous and live SHA-256 digests. The
independent spec review covered the exact first candidate corrected for UTF-8
and the subsequent addition of the merged cancellation requirement. The final manifest
digest is `0c398e976c8228b3c58af0c813cc9beabbc1e0eb6f0872cf409c279d1be40bf1`.

The synchronization guard verifies each live file, checks all 17 replacement blocks
against the canonical text, reverses the presentation edits in memory and verifies the
predecessor digest before evaluating historical evidence. It also rejects a substitution
of the original document for the migrated one. An empty Join removes an added summary.
A nonempty Join restores the original whitespace. Predecessor arrays retain displaced
requirement blocks. The historical fixture describes the reconstructed owner records.
The CLI validates the live files directly.

For future amendments follow the [normative source map](../normative-source-map.md).
Review the exact new delta, update affected live snapshots and verify that the previous
approved layer can still be reconstructed. Preserve predecessor evidence and account for
changed paths during archival. Review the manifest digest, directory counts, provenance
and installed verification counts on the integration commit. Never refresh hashes solely
to silence a failing check. Re-run the Infrastructure suite with the exact package feed.
