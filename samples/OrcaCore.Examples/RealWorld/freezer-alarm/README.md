# Open a maintenance ticket from an alarm

**Durable · [Source](OpenTicket.cs) · [All examples](../../README.md)**

A store freezer raises an alarm before anyone opens a service ticket.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world freezer-alarm
```

```text
freezer-alarm => page maintenance at store-4
```

## How it works

StartOrDeliver supplies both the ticket start data and the signal. The store key lets the operator retrieve the same ticket to see who should respond.

**Try a change** — Change the site in both the alarm and the start data. Use a separate ticket key for each new incident.

[Host setup](../ExampleHost.cs) · The console uses the in-memory durable provider. State lasts for this run. Use a persistent provider when workers must resume after a restart.
