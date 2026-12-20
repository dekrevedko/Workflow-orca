# Pass a value through a workflow

A caller wants a typed result from one operation. Start with 41, add one, then read the result from the handle. In an application the input could be a stock count and the step a newly received unit. The workflow lives only in this process.

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples
```

Look for this line among the host messages.

```text
result: 42
```

[Read the implementation](../../ExampleRunner.cs) · [Find a business example](../../README.md)
