# Reconcile a till at closing

**Durable · [Source](Reconciliation.cs) · [All examples](../../README.md)**

A shop compares sales less refunds against a cash deposit before closing the register.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world reconciliation
```

```text
reconciliation => short by 50 cents
```

## How it works

Two branches sum sales and refunds. The join subtracts the deposit from expected cash. Sales of 2,000 cents less 200 in refunds leave 1,800 expected against 1,750 deposited.

**Try a change** — Set the deposit to 1,800 cents to balance the till. Try 1,850 to see an overage.

[Host setup](../ExampleHost.cs) · The console uses the in-memory durable provider. State lasts for this run. Use a persistent provider when workers must resume after a restart.
