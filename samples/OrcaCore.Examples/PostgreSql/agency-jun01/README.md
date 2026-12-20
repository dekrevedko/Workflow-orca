# Build a renewal call list

**Small business · PostgreSQL · [Business SQL](InsuranceAgencyRenewalCalls.cs) · [All examples](../../README.md)**

An insurance agent needs a morning call list for active policies expiring in the first half of June.

## Run it

Follow the [database setup](../README.md) once. From the repository root, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --postgres agency-jun01
```

The first line reports the business result. The second gives the number of committed slices and the fresh schema name.

```text
Call policies 1, 2
```

## How it works

The query includes both June 1 and June 15. It excludes inactive policies and dates outside the window.

One transaction writes the result and its receipt together. A retry can look up the receipt before applying the change again. See the [workflow and transaction](../JobStore.cs) and [worker registration](../RunJob.cs).

**Try a change** — Extend the end date to June 16. Policy 3 joins the call list.
