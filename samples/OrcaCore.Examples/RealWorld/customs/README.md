# Release freight after clearance

**Durable · [Source](Customs.cs) · [All examples](../../README.md)**

A port sends clearance for a container before the carrier imports its manifest. How does the warehouse avoid missing the signal?

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world customs
```

```text
customs => release box-38
```

## How it works

The port sends an event keyed by box-38. The carrier starts the manifest later. Its wait uses the same container number, so the buffered clearance releases the freight.

**Try a change** — Change box-38 in both the event and the manifest. The event ID identifies the notification, while the container number connects it to the shipment.

[Host setup](../ExampleHost.cs) · The console uses the in-memory durable provider. State lasts for this run. Use a persistent provider when workers must resume after a restart.
