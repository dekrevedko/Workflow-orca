# Post a client payment

**Small business · PostgreSQL · [Business SQL](FintechInvoicePayment.cs) · [All examples](../../README.md)**

A freelancer receives a partial invoice payment. The customer gets credit for the full amount even though the processor deducts a fee.

## Run it

Follow the [database setup](../README.md) once. From the repository root, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --postgres freelance-receipt9
```

The first line reports the business result. The second gives the number of committed slices and the fresh schema name.

```text
Net 19450 cents, fee 550 cents
```

## How it works

The transaction reduces the invoice by 20,000 cents. It records a 550-cent fee separately and leaves 15,000 cents due.

One transaction writes the result and its receipt together. A retry can look up the receipt before applying the change again. See the [workflow and transaction](../JobStore.cs) and [worker registration](../RunJob.cs).

**Try a change** — Change the processor fee to 450. The cashbook net increases by 100 cents while the invoice balance stays the same.
