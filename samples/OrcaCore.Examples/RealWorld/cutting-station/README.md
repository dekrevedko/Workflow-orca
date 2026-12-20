# Schedule one laser cutter

**Durable · [Source](CuttingStation.cs) · [All examples](../../README.md)**

Two customer orders need panels from different sheets. The workshop has one cutter.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world cutting-station
```

```text
cutting-station => panels 4 + 3
```

## How it works

Each sheet acquires the same capacity-one resource around the cutting step. The step divides usable length into whole 30 cm panels. The two orders yield four and three panels.

**Try a change** — Change the second length from 95 to 120 cm. Both orders should now produce four panels.

[Host setup](../ExampleHost.cs) · The console uses the in-memory durable provider. State lasts for this run. Use a persistent provider when workers must resume after a restart.
