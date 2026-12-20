# Collect proof of delivery

**Durable · [Source](DeliveryProof.cs) · [All examples](../../README.md)**

A dispatcher needs a signed delivery record before closing a shipment.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world delivery-proof
```

```text
delivery-proof => pkg-42 signed by Lee
```

## How it works

A shipment waits up to 48 hours for a typed signature. The carrier sends it directly to the shipment instance. The next step copies the signer into the delivery record.

**Try a change** — Replace Lee with another signer. For a real callback, store the instance ID with the tracking number and use a stable event ID.

[Host setup](../ExampleHost.cs) · The console uses the in-memory durable provider. State lasts for this run. Use a persistent provider when workers must resume after a restart.
