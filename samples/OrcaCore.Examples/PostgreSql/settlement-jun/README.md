# Settle merchant card sales

**Enterprise batch · PostgreSQL · [Business SQL](FintechMerchantSettlement.cs) · [All examples](../../README.md)**

A processor needs a daily net amount for each merchant after reversals and fees.

## Run it

Follow the [database setup](../README.md) once. From the repository root, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --postgres settlement-jun
```

The first line reports the business result. The second gives the number of committed slices and the fresh schema name.

```text
5 merchants, 1023750 cents net
```

## How it works

The job excludes reversed captures and groups the remainder by merchant within each range. The final summary adds the ranges and deducts 30 cents per eligible capture.

Four slices cover 250 records each. Each slice commits its receipt with its own business changes. A retry can therefore skip work that already committed. See the [workflow and transaction](../JobStore.cs) and [worker registration](../RunJob.cs).

**Try a change** — Change the fee to 20 cents per capture and compare the resulting merchant net.
