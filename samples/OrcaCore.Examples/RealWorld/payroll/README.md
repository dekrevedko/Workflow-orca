# Prepare weekly payslips

**Durable · [Source](Payroll.cs) · [All examples](../../README.md)**

Payroll receives three timesheets in a particular order and needs the corresponding payslips in that same order.

## Run it

From the repository root with .NET 10, run

```sh
dotnet run --project samples/OrcaCore.Examples -- --real-world payroll
```

```text
payroll => B=24000,A=100000,C=14400
```

## How it works

The workflow multiplies hours by each employee’s rate in cents. A bounded loop prepares payslips and the join restores input order. These are illustrative gross amounts.

**Try a change** — Change employee B to 15 hours at 2,000 cents. Their first payslip should show 30,000 cents.

[Host setup](../ExampleHost.cs) · The console uses the in-memory durable provider. State lasts for this run. Use a persistent provider when workers must resume after a restart.
