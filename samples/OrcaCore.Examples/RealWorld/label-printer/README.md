# Share one shipping printer

**Ephemeral · [Source](LabelPrinter.cs) · [All examples](../../README.md)**

Three parcels are ready to leave, but the dispatch desk has one printer. Labels must stay in picking order.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world label-printer
```

```text
label-printer => SHIP-B2,SHIP-A1,SHIP-C3
```

## How it works

A bounded loop prepares labels. The transient pool models the physical printer and a step throttle limits label work. The join returns the labels in input order.

**Try a change** — Reorder the parcel IDs. The output order should follow the packing list.

[Host setup](../ExampleHost.cs) · The workflow runs in this process. Closing the console discards its state.
