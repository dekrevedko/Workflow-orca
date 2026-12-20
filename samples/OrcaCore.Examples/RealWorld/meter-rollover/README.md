# Close a billing period

**Durable · [Source](MeterRollover.cs) · [All examples](../../README.md)**

A utility closes the first billing period for one meter and needs to accept readings for the next period.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world meter-rollover
```

```text
meter-rollover => meter-9 waiting for period 2
```

## How it works

The close event identifies both meter and period. The step advances the period, then ContinueAsNew carries the meter forward. The console reports the next wait and cancels its demonstration worker.

**Try a change** — Change the meter serial in the start and event together. In a service, keep the next period active.

[Host setup](../ExampleHost.cs) · The console uses the in-memory durable provider. State lasts for this run. Use a persistent provider when workers must resume after a restart.
