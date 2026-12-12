# Stateful DAG provider verification

Run from the repository root with the repository's .NET SDK.

```powershell
dotnet run --project verification/lean/Stateful
dotnet run --project verification/lean/Stateful -- --negative-control
dotnet run --project verification/lean/Stateful -- --seed 20261211 1442695040888963407
```

Each of 500 FsCheck histories creates a fresh in-memory durable provider and a running DAG with four independent nodes. FsCheck generates command sequences of varying length for three owners. Commands acquire and poll requests, renew and release fences, cancel waiters, advance a manual clock, submit valid or invalid admissions, and replay receipts. Request identities and command targets follow from the current history, so shrinking can remove prerequisite commands and evaluate the resulting sequence from scratch.

The oracle predicts FIFO order, lease deadlines, fence identity, outcomes and stream version from a separate model. Each step checks the provider's checkpoint and event tail. New and rejected admissions also check the corresponding outbox identity. Receipt replay must return the original commit's version, including after fence loss. The run fails when a required outcome was never exercised. The test uses production wire encoders to prepare append payloads and a production wire decoder to read the checkpoint.

The executable prints the seed and gamma needed to replay the full FsCheck run. When a history fails, FsCheck prints the original input, the minimized command sequence and the first failing command's expected and observed values. Its shrinker removes contiguous blocks and then tries smaller arguments.

The negative control simulates a provider that rejects an otherwise successful exact replay when the original fence is no longer live. It mutates the response seen by the oracle while still calling the production provider. The command succeeds only if FsCheck finds the injected defect and shrinks the failing history to four commands, and those same commands pass against the unmodified response. With the default seed it shrinks 22 commands to `Poll(0,0) Write(0,0) Release(0,0) Replay(0,0)`. Here the first poll creates a request because the owner has no prior ticket.

This verifies sequential histories through the in-memory provider's event and outbox ports. A deterministic clock makes expiry replayable.
