# Fall back to a second quote

**Ephemeral · [Source](QuoteTimeout.cs) · [All examples](../../README.md)**

A sales agent needs a price while the primary quote service is silent.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world quote-timeout
```

```text
quote-timeout => backup quote 2625 cents
```

## How it works

The first lookup models a stalled supplier. A per-attempt timeout cancels it. The second attempt adds 125 cents to the base price and returns a backup quote.

**Try a change** — Change the backup surcharge to 75 cents. Keep the attempt cancellation token on the slow call.

[Host setup](../ExampleHost.cs) · The workflow runs in this process. Closing the console discards its state.
