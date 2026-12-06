# G09 implementation checkpoint

The exact source paths and byte hashes are in `G09-implementation-inputs.json`.
The prospective approved design and its review remain unchanged. This checkpoint
implements that design; current bookkeeping and final-head CI are separate gates.

Astra 6.2 formal and provider reviewers approved the recovery implementation after
the requested-ID null-safety correction and provider test strengthening. These
are commissioned same-session technical reviews, not outside-author approval.

Development evidence under `.codex-run/created-at-followup/`:

- The original compiled 33-row regression selection produced 30 intended failures
  and three preserved positives on design-only source. The first compile-error
  attempt is diagnostic and receives no credit. The same 33 then passed.
- The expanded compiled selection passed 44/44. It covers captured checkpoint W,
  complete/absent/partial metadata, malformed identities/prefixes, cancellation,
  I/O failure, actual losing native CAS, backwards clocks, unbound bookkeeping,
  both continue-as-new checkpoint-producing branches and exact JSON timestamps.
- The strengthened provider selection passed 4 InMemory/Fake, 3 PostgreSQL and
  3 SQL Server rows. Six lifecycle rows exercise 18 separate instances: actual
  parked checkpoint, cold provider root, then resume, cancel or terminate. Cold
  readbacks establish the missing metadata and wrong summary, and verify that
  handle binding changes neither record. Raw summary assertions precede snapshot
  access. Four inherited round trips compare both 100ns ticks and offsets.
- Two source faults fail their named assertions: omitted InMemory clone dates
  (one failure, Fake healthy) and taking UpdatedAt beyond captured W (one failure).
  Restored passing flanks are 2/2 and 1/1. The first control launch used the wrong
  assertion discriminator and is diagnostic; `controls-v2` is the reviewed run.
- The wire probe's actual current aggregate writer feeds a genuinely old 96914199
  package DTO reader, then current native checkpoint recovery consumes the exact
  rewritten bytes. Three native processes exit zero, dropping exactly the two
  new dates and preserving three nondefault continuation values. Independent
  expected dates retain 100ns ticks and distinct offsets. The two current
  processes use separate InMemory stores with equivalent histories; this is a
  wire handoff, not one shared physical store or a full old-host restart.
- The broad durable run initially exposed four invalid fragment-import fixtures:
  315 pass/4 fail. After an Astra-reviewed fixture-only amendment, all 319 pass.
  The old D01 writer exported registration/match fragments, not its genesis fact.
  The importer now explicitly authors a synthetic matching start and W2/W3 while
  keeping all 13 captured files and consumer assertions unchanged. Its new origin
  assertions describe that synthetic seed; no historical provenance is invented.
- The Release solution build has zero warnings/errors. Candidate API capture
  shows exactly two nullable init properties in Provider.Abstractions and no other
  public change. Applying/requalifying that baseline and live source pins follows.

Earlier provider `*-final` runs that used reference equality for reloaded value
identities are diagnostic failures. Only the later `*-reviewed` rows count.
Ignored probe code and raw receipts will be retained with hashes in the G09 packet;
old G00–G08/D/E/R evidence keeps its executed identities.

Limits remain as reviewed: legacy/partial checkpoints need retained history;
complete modern pairs use the ordinary two-read path. A winning projection write
heals an old drifted summary. Read-only and terminal rows with no subsequent write
are not bulk-migrated. No merge or release is authorized by this checkpoint.
