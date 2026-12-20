# Pay tax bills from escrow

**Enterprise batch · PostgreSQL · [Business SQL](MortgageEscrowReconciliation.cs) · [All examples](../../README.md)**

A mortgage servicer needs to pay funded tax bills and send shortages to a review queue.

## Run it

Follow the [database setup](../README.md) once. From the repository root, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --postgres escrow-jun
```

The first line reports the business result. The second gives the number of committed slices and the fresh schema name.

```text
750 tax payments
```

## How it works

An update debits only accounts with sufficient funds. Its returned rows create the payment instructions. The other 250 accounts retain their balances.

Four slices cover 250 records each. Each slice commits its receipt with its own business changes. A retry can therefore skip work that already committed. See the [workflow and transaction](../JobStore.cs) and [worker registration](../RunJob.cs).

**Try a change** — Increase the escrow balance for an underfunded account to its exact bill. It should move from review to payment.
