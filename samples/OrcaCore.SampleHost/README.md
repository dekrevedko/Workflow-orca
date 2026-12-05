# OrcaCore durable sample host

Run the process-local durable approval example from the repository root.

```powershell
dotnet run --project samples/OrcaCore.SampleHost -- --approval-example --environment Development
```

The host stages a typed definition, resolves its exact reference, and starts
two orders. The first reaches a descriptor-based wait. The second receives
approval first, returns typed output, and delivers its published result to the
example dispatcher. The sample checks both outputs and dispatches.

Each order takes one ticket from the preparation pool and releases it before
waiting for approval. The ticket reserves logical workflow capacity. A
database connection, when using a relational provider, is used for storage
operations and returned separately. Finishing the second order while the first
still awaits approval demonstrates the scope boundary with capacity one.

The in-memory provider retains data for the life of this process. The
dispatcher records receipt in this process. A production broker adapter
returns success after its external transport confirms delivery and handles
retries by event identity.

Omit `--approval-example` to run the minimal durable host with its explicit
provider and engine registrations.
