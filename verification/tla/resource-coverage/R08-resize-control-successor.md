# R08 current R02 replay mutation successor

Actual hosted82f5673b R02 Controls fails correctly without kill credit: six faults
reach their named assertions with passing flanks, then CurrentReceiptOnReplay
produces CS0103 and no native TRX. AppendOnResizeReplay/StaleShrinkCommit are not
reached. Preserve this failed gate; compile failure is never a killed mutant.

R07 extracted ResizeReplaySnapshot(LoadedGovernanceState loaded, PoolDocument pool,
ResizeOperationDocument recorded). Its modern stored-response branch remains the
one exact mutation anchor. The old injected ManagementSnapshot(state,pool) now uses
an out-of-scope identifier. Substitute loaded.State, the same already validated
current state available to the helper. No product body changes; the mutant still
returns the current response instead of the historical stored Applied snapshot.

Keep all nine registered controls and all cases/oracles/discriminators unchanged.
CurrentReceiptOnReplay must compile and fail exactly R02.HistoricalReceipt in
QueueResizeAsync; require its actual before/after passing TRXs, complete counters,
raw reversible patch and exact restored bytes. Fresh clean successor must execute
all9kills/18positiveflanks with zero compilation/setup/time-out/survived credit.
Review any derived CURRENT digest links without editing historical source records.
All other maintained area/inherited workflows and actual final-HEAD hosted gates
remain required; six earlier kills cannot close the old failed job.

Observed hosted source82f5673b, run46737009150/attempt1/job142963503405,
artifact15536283457. Service and downloaded ZIP SHA256
3641ad63dc13fa29b917ad236aaf639232eae110092c63a7da9a1d28491b0064.
No runtime, model, normative or public API change is proposed. This is a scoped
verification mutation repair, not approval to weaken an oracle or omit a fault.
