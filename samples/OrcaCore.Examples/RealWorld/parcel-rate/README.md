# Choose a parcel carrier

**Ephemeral · [Source](ParcelRate.cs) · [All examples](../../README.md)**

A shop compares the courier and the postal service before it quotes shipping at checkout.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world parcel-rate
```

```text
parcel-rate => 6 kg for 630 cents
```

## How it works

Each branch calculates a rate from the same parcel weight. The join takes the lower quote. For six kilograms the postal service charges 630 cents and the courier charges 740.

**Try a change** — Try a two-kilogram parcel. The courier now wins at 380 cents.

[Host setup](../ExampleHost.cs) · The workflow runs in this process. Closing the console discards its state.
