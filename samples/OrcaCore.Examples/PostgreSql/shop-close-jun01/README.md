# Match daily deposits

**Small business · PostgreSQL · [Business SQL](BankDepositMatching.cs) · [All examples](../../README.md)**

A shop owner needs to explain why the bank feed and the closing report disagree.

## Run it

Follow the [database setup](../README.md) once. From the repository root, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --postgres shop-close-jun01
```

The first line reports the business result. The second gives the number of committed slices and the fresh schema name.

```text
A=matched, B=difference, C=missing, D=unknown
```

## How it works

A full join retains entries from both sides. A matches, B differs by 200 cents, C has no bank entry and D has no register entry.

One transaction writes the result and its receipt together. A retry can look up the receipt before applying the change again. See the [workflow and transaction](../JobStore.cs) and [worker registration](../RunJob.cs).

**Try a change** — Change B in the bank feed to 8,000. Its status becomes matched.
