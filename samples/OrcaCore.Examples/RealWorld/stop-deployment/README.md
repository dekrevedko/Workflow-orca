# Withdraw a software release

**Durable · [Source](StopDeployment.cs) · [All examples](../../README.md)**

Operations withdraws version 17 before the release manager approves it.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world stop-deployment
```

```text
stop-deployment => release Terminated
```

## How it works

A durable workflow waits for approval. The operator terminates that specific run and reads its terminal status. A withdrawn release must have its own identity separate from the next deployment.

**Try a change** — Use a new version and start key for a replacement release. Reserve termination for a deliberate operator decision.

[Host setup](../ExampleHost.cs) · The console uses the in-memory durable provider. State lasts for this run. Use a persistent provider when workers must resume after a restart.
