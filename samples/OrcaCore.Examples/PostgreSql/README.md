# Run a business job with PostgreSQL

The console uses synthetic records in a new `sample_…` schema on each run. Use a disposable database where your role can create schemas. The job leaves the schema available for inspection. A second command creates a new dataset.

## Start a disposable database

Run these PowerShell commands from the repository root with Docker running Linux containers and the .NET 10 SDK installed. The container listens on a randomly assigned loopback port. Keep the same terminal for the next step.

```powershell
$env:POSTGRES_PASSWORD = [guid]::NewGuid().ToString("N")
$container = docker run --rm -d -p 127.0.0.1::5432 -e POSTGRES_PASSWORD postgres:17-alpine
$port = (docker port $container 5432).Split(":")[-1]
$env:ORCACORE_SAMPLE_POSTGRES = "Host=127.0.0.1;Port=$port;Database=postgres;Username=postgres;Password=$env:POSTGRES_PASSWORD"
docker exec $container pg_isready -h 127.0.0.1 -U postgres
```

Wait for `accepting connections`. Run the last command again if PostgreSQL is still starting. If you already have a disposable database, set `ORCACORE_SAMPLE_POSTGRES` directly and skip the Docker steps.

## Choose a job

```powershell
dotnet run --project samples/OrcaCore.Examples -- --postgres
dotnet run --project samples/OrcaCore.Examples -- --postgres clinic-slot7
dotnet run --project samples/OrcaCore.Examples -- --postgres warehouse-jun
```

The clinic books client 102. The warehouse creates 800 picks across four committed slices. To inspect receipts, replace `sample_NAME` with the schema printed by that run.

```powershell
docker exec $container psql -U postgres -c "SELECT batch, slice FROM sample_NAME.job_receipt ORDER BY slice"
```

[RunJob.cs](RunJob.cs) creates the schema, supplies seed rows and starts a worker. [JobStore.cs](JobStore.cs) defines both workflow shapes. A business receipt and the related writes commit together. If a worker loses an acknowledgement, retrying the same operation recovers its receipt. Another operation targeting the same batch and slice skips it. For a real import, keep the dataset and slice boundaries stable for as long as a retry is possible.

## Run protected bank postings

Use the same disposable database and environment variable as above. Run the following from the repository root.

```powershell
dotnet run --project samples/OrcaCore.Examples -- --protected-bank
```

[ProtectedBank.cs](ProtectedBank.cs) starts three Durable hosts in one process. Four waves of 16 postings share two pools with four units each. Each posting needs one ticket from each pool. The first attempt for every ninth input starting at zero fails after writing the receipt and balance. The integration rolls back the entire transaction, records a separate durable proof and lets the workflow retry. The command checks all eight balances and prints the schema and the following totals.

| Receipts | Verified rollbacks | Reserved units | Queued requests |
|---:|---:|---:|---:|
| 64 | 8 | 0 | 0 |

The operation ID deduplicates business writes across retries. The dispatch correlation identifies just one invocation. Each host registers the same `ProtectedEffectPolicy` and a read-only `IProtectedEffectReader`. Only the integration that owns every effect can attest a rollback. A lost commit response, a separate message send, or a crash before the proof is recorded leaves the outcome uncertain. Never infer rollback from a missing business receipt.

This demonstration uses one database role and a fresh schema. In a deployment restrict evidence writes to the trusted integration, grant readers only the necessary lookup rights, keep the issuer and definition stable across workers and retain proof through reconciliation. If the integration cannot establish the outcome, [verify settlement before confirming a stop](../../../docs/testing/real-world-resource-leases.md#protected-bank-recovery).

## Finish

If you started the disposable container above, stopping it removes its database and all example schemas.

```powershell
docker stop $container
Remove-Item Env:ORCACORE_SAMPLE_POSTGRES, Env:POSTGRES_PASSWORD
```

[Browse all jobs](../README.md#small-business-transactions)
