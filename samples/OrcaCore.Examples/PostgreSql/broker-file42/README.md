# Request missing mortgage documents

**Small business · PostgreSQL · [Business SQL](MortgageBrokerMissingDocuments.cs) · [All examples](../../README.md)**

A broker needs to ask an applicant only for documents missing from their own file.

## Run it

Follow the [database setup](../README.md) once. From the repository root, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --postgres broker-file42
```

The first line reports the business result. The second gives the number of committed slices and the fresh schema name.

```text
Request valuation for file 42
```

## How it works

The checklist requires income, valuation and a statement. File 42 lacks a valuation. File 43 has one, so matching on both document and file matters.

One transaction writes the result and its receipt together. A retry can look up the receipt before applying the change again. See the [workflow and transaction](../JobStore.cs) and [worker registration](../RunJob.cs).

**Try a change** — Add a valuation to file 42. The follow-up queue should be empty.
