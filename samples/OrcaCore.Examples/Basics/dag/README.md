# Use the output of an earlier task

A dispatch task needs an answer from a preceding calculation. The first node turns 40 into 41. The next receives that value and adds one more. Look at the dependency and the input mapping together. The host uses the in-memory durable provider.

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --dag
```

Look for this line among the host messages.

```text
DAG dependent output: 42
```

[Read the implementation](../../DagExample.cs) · [Find a business example](../../README.md)
