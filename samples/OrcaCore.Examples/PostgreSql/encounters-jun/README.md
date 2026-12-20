# Prepare a billing export

**Enterprise batch · PostgreSQL · [Business SQL](HealthcareEncounterExport.cs) · [All examples](../../README.md)**

A billing team wants to submit only signed encounters with an identified payer.

## Run it

Follow the [database setup](../README.md) once. From the repository root, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --postgres encounters-jun
```

The first line reports the business result. The second gives the number of committed slices and the fresh schema name.

```text
600 encounters ready
```

## How it works

The job sends eligible encounters to the billing queue. It records an explanation for the remaining 400 rows, checking the signature first.

Four slices cover 250 records each. Each slice commits its receipt with its own business changes. A retry can therefore skip work that already committed. See the [workflow and transaction](../JobStore.cs) and [worker registration](../RunJob.cs).

**Try a change** — Give every encounter a payer. Only the 250 unsigned rows should still need correction.
