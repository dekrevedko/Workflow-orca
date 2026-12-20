# Notify a clinic when a report is ready

**Durable · [Source](LabReport.cs) · [All examples](../../README.md)**

A laboratory wants to send a report link to a clinic after a batch completes.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world lab-report
```

```text
lab-report => batch-8 dispatched reports/batch-8.pdf
```

## How it works

The workflow publishes a link through the durable outbox. A local mailbox stores one link per event ID and acknowledges delivery. The caller waits for the receipt as well as workflow completion.

**Try a change** — Change the report path to include the clinic name. Use a persistent receipt store in a real dispatcher.

[Host setup](../ExampleHost.cs) · The console uses the in-memory durable provider. State lasts for this run. Use a persistent provider when workers must resume after a restart.
