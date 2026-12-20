# Expire an unclaimed pickup

**Ephemeral · [Source](PickupExpiry.cs) · [All examples](../../README.md)**

A parcel locker needs to free a compartment if the customer never opens it.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world pickup-expiry
```

```text
pickup-expiry => uncollected parcel: TimedOut
```

## How it works

The locker ID connects a scan to its parcel. No scan arrives in this run. A short workflow deadline stands in for the collection window and the caller handles the timeout.

**Try a change** — Extend the collection window to two seconds to see when the expiry becomes visible.

[Host setup](../ExampleHost.cs) · The workflow runs in this process. Closing the console discards its state.
