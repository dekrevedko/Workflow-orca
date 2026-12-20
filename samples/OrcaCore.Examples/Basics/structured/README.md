# Combine independent results

An order desk may need several prices, an exception review and an ordered batch. The first workflow joins two calculations. The next keeps a successful result when a branch fails. The last maps three inputs and joins them in their original order.

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --structured
```

Look for this line among the host messages.

```text
Parallel [8, 5], one successful branch [4], one failure requires review, ForEach [30, 10, 20].
```

[Read the implementation](../../StructuredExample.cs) · [Find a business example](../../README.md)
