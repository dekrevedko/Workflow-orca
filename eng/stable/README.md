# Rehearse and promote OrcaCore 1.0.0

The [acceptance checklist](../../docs/v1-acceptance-checklist.md#stable-package-and-publication-gates)
tracks release decisions. Only the exact stable version `1.0.0` is enabled.
The current release is [RC1](../../docs/releases/1.0.0-rc.1/README.md).
There is no stable approval record in this change.

## Rehearse without publishing

From a clean checkout use a fresh output directory outside the checkout.
The following PowerShell commands build once and test the local feed.

```powershell
$feed = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
python -B -m unittest discover -s eng/stable
./eng/Pack-Packages.ps1 -Version 1.0.0 -OutputDirectory $feed
./eng/Test-Publishing.ps1 -Version 1.0.0 -SourceCommit (git rev-parse HEAD) -PackageDirectory $feed
./eng/Test-Packages.ps1 -Version 1.0.0 -PackageDirectory $feed
```

For the hosted rehearsal, dispatch **Native package support qualification**
(`ephemeral-native-support.yml`) on master with `package-version=1.0.0`,
`run-ci=true`, and `existing-release=false`. This read-only workflow builds the
`orcacore-packages` archive once. Both operating systems use the same twelve
packages for JIT, trimming and AOT. Inspect the six receipts, aggregate job,
provider tests, coverage and acceptance evidence. Start a fresh dispatch if an
attempt fails. Only the first attempt of a successful run can be promoted.

## Independent qualification

1. Download the original Actions ZIP by artifact ID before it expires. Verify
   its SHA-256 against GitHub's digest. Keep the original `SHA256SUMS` bytes.
   Record the exact source, tree, numeric run and artifact IDs, and archive
   digest in `build.json` using the [RC1 format](../../docs/releases/1.0.0-rc.1/optimized/build.json).
2. Use a fresh checkout of that source and the downloaded packages. Run
   `Test-ReleasePackages.ps1` and `Test-Packages.ps1` on this feed. For
   `eng/qualification/Test-Rc1.ps1` and `Invoke-Rc1WorkerLoss.ps1`, supply
   `-Version 1.0.0 -ReleaseRecordDirectory <record> -PackageDirectory <feed> -EvidenceDirectory <new-directory>`.
   The record contains the two files from step 1. Run the [PostgreSQL campaign](../qualification/PostgreSqlV1/README.md)
   on the agreed hosts with the same version, feed and source. Audit its logs
   using `check_rc1_load.py --restore-jobs 4 --version 1.0.0 --source <sha> --checksums <record>/SHA256SUMS <evidence>`
   for an isolated `-ParallelRestore` trial. Repeat the [ephemeral pilot](../qualification/EphemeralV1/README.md)
   on the same archive. Use 720 minutes for each local reference workload.
   Report every missed throughput, p95 or restore-time target. These three
   measures are advisory for 1.0.0. Require successful restore and drain,
   accurate measurements and complete correctness and continuity checks.
   For the two hosted PostgreSQL jobs, commit only the build pin and original
   manifest under `docs/releases/1.0.0/` on a qualification branch based on
   the package source. Include `version`, `attempt` and `manifestSha256` in the
   [build record](../../docs/releases/1.0.0-rc.2/recovery/build.json).
   Dispatch `rc1-operations.yml` with `build=stable` on that branch. It accepts
   only a successful first native workflow dispatch from master. It has read
   access and cannot publish packages.
3. Record the independent verdict, reviewer, exact build, checks and limitations
   in `independent-review.md`. Include the API, compatibility, engine verification,
   OpenSpec, operations and distribution decisions. Replace the [draft](../../docs/release-1.0.0-draft.md)
   with final release notes in `release-notes.md` when approved.
4. Review those four files under `docs/releases/1.0.0/` on master. After owner
   approval, a separate `promotion.json` there must have `version` equal to
   `1.0.0`, `decision` equal to `approved` and a `sha256` object mapping each
   of the four exact filenames to its lowercase SHA-256. Hash the committed
   bytes, including line endings. The dispatch digest binds this decision
   to those files. Review and authorization remain human decisions.

## Distribution policy proposed for review

Keep the original unsigned NuGet archives and their SHA-256 manifest on GitHub.
GitHub Packages must return the identical bytes. NuGet.org adds its repository
signature. Verify each signature with the SDK and compare every original ZIP
entry, allowing only the added signature. Keep repository URL and exact commit
in every package. This path publishes no symbol packages and makes no SourceLink
debugging guarantee. If author signing, symbol distribution or SourceLink is
required, revise the pipeline before building the candidate and qualify the
resulting artifacts. Never sign or repack a qualified feed during promotion.

## Publication after approval

Use three separate manual runs of `release.yml` on master with
`version=1.0.0`, `promotion-sha256` set to the reviewed digest of
`promotion.json`, and `source-commit` empty. A stable tag never starts this workflow.

| Run | Selected mode | Required result before continuing |
| --- | --- | --- |
| 1 | Both registry flags off | Original CI archive, native jobs, source and manifest verified. GitHub release `v1.0.0` points to that source. Inspect the published assets and notes. |
| 2 | Only `nuget-only` | All twelve identities, signatures and original entries match. The fresh consumer returns `42`. |
| 3 | Only `github-packages-only` | All twelve registry downloads match release hashes. Check repository links and visibility. |

Retry a registry through its own flag only. Registry runs verify the existing
release tag, channel, source, manifest and package bytes before publishing.
An expired artifact before GitHub publication requires a fresh build and
qualification. Preserve logs and investigate any mismatch before proceeding.
After publication, record the actual jobs, tag and verification in the release
index and update the installation guides, Pages and Wiki.
