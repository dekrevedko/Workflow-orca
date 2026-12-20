# Pay a merchant once

**Durable · [Source](Payout.cs) · [All examples](../../README.md)**

A marketplace sends a merchant a payout of 17,500 cents. Retrying a payment request must preserve the transfer identity.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world payout
```

```text
payout => 1 transfer of 17500 cents
```

## How it works

The step uses its logical operation ID as the bank reference. The local bank stores one transfer per reference. A production adapter must send that reference to a bank that supports idempotent requests.

**Try a change** — Adjust the payout amount. When connecting a payment provider, store its receipt alongside the operation ID.

[Host setup](../ExampleHost.cs) · The console uses the in-memory durable provider. State lasts for this run. Use a persistent provider when workers must resume after a restart.
