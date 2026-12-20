# Price a wholesale order

**Ephemeral · [Source](Wholesale.cs) · [All examples](../../README.md)**

A distributor offers 10% off when a customer buys at least ten units. What happens when a buyer adds one item to a nine-unit order?

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world wholesale
```

```text
wholesale => 9 units 2250 cents, 10 units 2250 cents
```

## How it works

The pricing rule changes the discount on the volume branch. At 250 cents per item, the tenth item costs exactly as much as the discount saves.

**Try a change** — Change the threshold to 11. Both orders now pay the regular price.

[Host setup](../ExampleHost.cs) · The workflow runs in this process. Closing the console discards its state.
