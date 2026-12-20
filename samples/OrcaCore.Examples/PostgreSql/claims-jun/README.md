# Set aside claim reserves

**Enterprise batch · PostgreSQL · [Business SQL](InsuranceClaimsReserve.cs) · [All examples](../../README.md)**

An insurer imports 1,000 claims. Reviewers must examine potential duplicates before funds are reserved.

## Run it

Follow the [database setup](../README.md) once. From the repository root, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --postgres claims-jun
```

The first line reports the business result. The second gives the number of committed slices and the fresh schema name.

```text
900 reserves
```

## How it works

Every tenth claim goes to review. The other 900 receive a reserve equal to the billed amount less the illustrative 2,500-cent deduction.

Four slices cover 250 records each. Each slice commits its receipt with its own business changes. A retry can therefore skip work that already committed. See the [workflow and transaction](../JobStore.cs) and [worker registration](../RunJob.cs).

**Try a change** — Flag every fifth claim instead. Expect 800 reserves and 200 reviews.
