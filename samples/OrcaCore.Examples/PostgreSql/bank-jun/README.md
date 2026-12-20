# Post both legs of a transfer

**Enterprise batch · PostgreSQL · [Business SQL](BankPairedLedgerPosting.cs) · [All examples](../../README.md)**

A bank imports 1,000 transfers. Every debit must have an equal credit before the batch is considered posted.

## Run it

Follow the [database setup](../README.md) once. From the repository root, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --postgres bank-jun
```

The first line reports the business result. The second gives the number of committed slices and the fresh schema name.

```text
2000 ledger entries
```

## How it works

Two inserts use the same transfer IDs inside one transaction per range. The debit is negative and the credit positive. Each transfer sums to zero.

Four slices cover 250 records each. Each slice commits its receipt with its own business changes. A retry can therefore skip work that already committed. See the [workflow and transaction](../JobStore.cs) and [worker registration](../RunJob.cs).

**Try a change** — Change the transfer amounts and compare debit and credit totals. The job still produces 2,000 entries.
