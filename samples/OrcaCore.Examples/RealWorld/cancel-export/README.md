# Withdraw a pending export

**Ephemeral · [Source](CancelExport.cs) · [All examples](../../README.md)**

An auditor cancels a report request while the archive service is still preparing the file.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world cancel-export
```

```text
cancel-export => export Cancelled
```

## How it works

The workflow waits for an archive notification. The caller requests cancellation, then waits for work to settle before closing its host.

**Try a change** — Change the export key when you request a different archive. In a service, keep the handle with the request so the user can cancel it later.

[Host setup](../ExampleHost.cs) · The workflow runs in this process. Closing the console discards its state.
