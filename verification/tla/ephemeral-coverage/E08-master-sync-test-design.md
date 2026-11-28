# E08 final master integration qualification

Status: design approved by Astra 6.2 before conflict reconciliation; merged-tree
execution and final integration review remain pending. The original E08 report,
review, manifest and ZIP retain their frozen qualification identity.

The final precommit fetch advanced master from `2e1afcc2` to
`131cfbd01e225c942ddc6d920839f812c0a3cbef`, merging PR #49's first usable addressed
DAG wake. Preserve the independently approved E08 closeout at `e25356be` before
integrating this work. Do not relabel `5292f94b` evidence as a merged-tree run.

## Reconciliation boundaries

Incoming work changes 35 files in providers, provider certification, provider
requirements and shared corpus/coverage guards. It changes no ephemeral/Core/
OrcaCore abstraction runtime or corresponding test input, model semantics,
configuration, bound, tool pin, checker or qualification wrapper/workflow.
Provider source should remain byte-identical to the incoming master. No durable
or provider implementation is being authored as part of this integration.

Reconcile the seven explicit conflicts and the automatically merged canonical
hash pins by composing both reviewed amendments:

- Retain both exact post-gate registry rows, ancestry checks and authenticated
  historical projection chains. No generic exemption or deleted assertion.
- Merge the source inventories by actual path/declared members. Expected combined
  totals are 441 physical files /1,838 declarations and 285 active files /1,150
  declarations; 866 retired dispositions remain unchanged. Recompute through the
  maintained guard, rather than trusting those predicted counts.
- Combine E06's 247 provenance rows with the incoming one added DAG requirement.
  Expect 248 rows /66,474 bytes: 211 synchronized, 34 superseded and three declared
  requirements outside canonical, zero pending. Removing the new row must recover
  E06's record; removing the four E06 rows must recover master's 244-row record.
- Retain 16 complete canonical documents: combined content-record SHA-256
  `9ee2d65b752a930dbf7d763bb06ffb771fda0a51a46b5106515392b959178ff2`.
  Removing continuation must recover master's pinned 15-document record;
  authenticated wake/pilot projections must still recover older pins.
- Expect 58 active capability directories /4,665 bytes, SHA-256
  `cf8b19f3c4fd42e056115c2b2c2b0ddbfa541b7739401b92a0b2de2cfa60a41d`.
  Create one additive integrated provenance artifact under the existing E06 change.
  Permanently pin both former current records and the incoming proposal alongside
  the old catalog: 53 superseded artifacts. Do not mutate those predecessors.
- Preserve the auto-merged package provenance's four incoming provider digests and
  E04/E06 runtime/Core digests. Check actual source and a fresh exact package feed.

## Frozen differential qualification

Commit an immutable two-parent merged checkpoint before final execution, so both
amendment ancestor assertions and clean-source wrappers apply to the actual cut.
Retain raw commands, logs, TRXs, source records and exact outcomes in an additive
integration manifest/archive.

1. Build a machine attestation comparing the full semantic input set to the
   original E08 cut: all adopted model directories, imported modules/configs and
   profile manifests, wait inputs, common/dedicated runners, toolchain/bootstrap,
   registry/wrappers/workflows and owning ephemeral/Core/abstraction/test inputs.
   Require the same selected path set and byte-identical hashes. Broad source
   manifests change through shared guard/provider and closeout records; classify
   those separately. The original 216 profiles, wait28, runner6 and historical
   twelve searches keep their original revisions and limits.
2. Run the complete maintained runtime wrapper freshly: all 691 ephemeral,
   408 core and 47 required guard names. Additional passing rows are permitted;
   no missing, skipped, failed, duplicate or zero-case credit.
3. Run the complete required DeveloperSurface guard lane, including every
   affected corpus, historical, declaration and package guard. Preserve the
   repository's explicit ExpectedRed planning-sentinel disposition rather than
   treating it as product execution credit. Record exact selected names/outcomes.
4. Run strict OpenSpec validation of the full integrated tree, current validator,
   workflow routing and historical wait compatibility checks. Retain actual corpus
   recomputation, not just a fixture edit or manually assembled TSV.
5. Pack all twelve current packages to a new feed after the merged Release build.
   Run the source/assembly/feed guard in a separately scoped child environment;
   the ordinary runtime wrapper deliberately removes old supplied feeds.
6. Run the five fast incoming in-memory first-usable-wake schedules as an
   integration regression. Verify all incoming provider implementation bytes
   match master and cite its existing provider evidence; do not claim a fresh
   PostgreSQL/SQL Server container run.

Have Astra review the reconciled implementation and all merged-tree evidence.
Update only current area/ledger handoff records afterward, fetch master again,
commit coherent integration closeout and leave the branch clean. A further
relevant master advance requires the same affected-input audit before completion.
