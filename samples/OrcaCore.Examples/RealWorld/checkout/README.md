# Calculate an order total

**Ephemeral · [Source](Checkout.cs) · [All examples](../../README.md)**

A customer checks out two items at 799 cents each. The store needs a total and a reference it can use if the browser resubmits the order.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world checkout
```

```text
checkout => Order 291 totals 1598 cents
```

## How it works

The workflow accepts a typed cart and returns an integer number of cents. The caller starts it with the checkout key. Reuse that key for the same cart in the same host.

**Try a change** — Change the quantity to three and use a new checkout key. The total becomes 2,397 cents.

[Host setup](../ExampleHost.cs) · The workflow runs in this process. Closing the console discards its state.
