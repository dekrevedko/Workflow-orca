# Schedule an invoice reminder

**Durable · [Source](PaymentReminder.cs) · [All examples](../../README.md)**

The accounts team gives a customer a grace period before sending a reminder.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world payment-reminder
```

```text
payment-reminder => remind invoice-37
```

## How it works

The invoice number becomes workflow state. A durable delay resumes the workflow and the output names the invoice to contact. The sample compresses the grace period to 200 milliseconds.

**Try a change** — Set the delay to two seconds. In a billing service, check the outstanding balance again before sending a reminder.

[Host setup](../ExampleHost.cs) · The console uses the in-memory durable provider. State lasts for this run. Use a persistent provider when workers must resume after a restart.
