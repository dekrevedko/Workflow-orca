# Plan a warehouse pickup

**Ephemeral · [Source](Pallets.cs) · [All examples](../../README.md)**

A loading team needs to know how many full pallets to stage and how many loose cases to reserve for the van.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world pallets
```

```text
pallets => 2 pallets, 5 loose cases
```

## How it works

Each turn of the loop moves 24 cases onto one pallet. The remaining case count drives both the next decision and the final loading note.

**Try a change** — Pack 72 cases instead of 53. The third pallet should leave no loose cases.

[Host setup](../ExampleHost.cs) · The workflow runs in this process. Closing the console discards its state.
