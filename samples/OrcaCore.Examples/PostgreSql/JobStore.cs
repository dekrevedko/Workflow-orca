using Npgsql;

namespace OrcaCore.Examples.PostgreSql;

public sealed record SqlJob(string Batch, bool Partitioned, string Seed, string Apply, string Summary)
{
    public static IReadOnlyList<SqlJob> All =>
    [
        EnterpriseJobs.InsuranceClaimsReserve,
        EnterpriseJobs.HealthcareEncounterExport,
        EnterpriseJobs.MortgageEscrowReconciliation,
        EnterpriseJobs.EStoreInventoryAllocation,
        EnterpriseJobs.FintechMerchantSettlement,
        EnterpriseJobs.BankPairedLedgerPosting,
        SmallBusinessJobs.InsuranceAgencyRenewalCalls,
        SmallBusinessJobs.HealthcareClinicWaitlist,
        SmallBusinessJobs.MortgageBrokerMissingDocuments,
        SmallBusinessJobs.EStoreReturnRestocking,
        SmallBusinessJobs.FintechInvoicePayment,
        SmallBusinessJobs.BankDepositMatching
    ];

    public Slice[] Slices() => Enumerable.Range(0, Partitioned ? 4 : 1)
        .Select(number => new Slice(Batch, number)).ToArray();
}

public sealed record Slice(string Batch, int Number, bool Applied = false);
internal sealed record Schedule(Slice[] Slices, int Applied = 0);

public class JobStore(NpgsqlDataSource data, SqlJob job)
{
    // The batch identifies an immutable source snapshot. The workflow start key identifies one execution.
    public DurableWorkflowDefinition<Slice[], int> Definition { get; } = Build(job.Partitioned);

    private static DurableWorkflowDefinition<Slice[], int> Build(bool partitioned)
    {
        if (!partitioned)
            return Workflow.Durable<Slice>(DefinitionId.Parse("84d743e2-9543-4a14-81e5-fbd39d901004"), DefinitionVersion.Initial)
                .Init<Slice[]>(input => input.Single())
                .Then<ApplySlice>().WithRetry(3)
                .End(s => s.Value.Applied ? 1 : 0)
                .Build();

        return Workflow.Durable<Schedule>(DefinitionId.Parse("84d743e2-9543-4a14-81e5-fbd39d901005"), DefinitionVersion.Initial)
            .Init<Slice[]>(input => new Schedule(input))
            .ForEach<Slice, Slice, bool>(s => s.Value.Slices, ForEachOptions.Create(maxItems: 4, maxConcurrency: 2),
                item => item.Item, body => body.Then<ApplySlice>().WithRetry(3).Return(s => s.Value.Applied))
            .WhenAll((s, results) => s.Value with { Applied = results.Count(r => r.Result) })
            .End(s => s.Value.Applied)
            .Build();
    }

    internal async Task<bool> ApplyAsync(Slice slice, StepOperationId operation, CancellationToken token)
    {
        if (slice.Batch != job.Batch) throw new InvalidOperationException("Unexpected source snapshot.");
        await using var connection = await data.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using var claim = new NpgsqlCommand("""
            INSERT INTO job_receipt(batch, slice, operation) VALUES ($1, $2, $3) ON CONFLICT DO NOTHING
            """, connection, transaction);
        claim.Parameters.AddWithValue(slice.Batch);
        claim.Parameters.AddWithValue(slice.Number);
        claim.Parameters.AddWithValue(operation.Value);
        if (await claim.ExecuteNonQueryAsync(token) == 0)
        {
            // A retry of the original operation recovers its success. A different run skips this slice.
            await using var existing = new NpgsqlCommand(
                "SELECT operation FROM job_receipt WHERE batch=$1 AND slice=$2", connection, transaction);
            existing.Parameters.AddWithValue(slice.Batch);
            existing.Parameters.AddWithValue(slice.Number);
            var owner = (string?)await existing.ExecuteScalarAsync(token);
            await transaction.CommitAsync(token);
            return owner == operation.Value;
        }

        await using var apply = new NpgsqlCommand(job.Apply, connection, transaction);
        if (job.Partitioned)
        {
            apply.Parameters.AddWithValue("lo", 250 * slice.Number + 1);
            apply.Parameters.AddWithValue("hi", 250 * (slice.Number + 1));
        }
        await apply.ExecuteNonQueryAsync(token);

        await CommitAsync(transaction, slice, token);
        return true;
    }

    protected virtual Task CommitAsync(NpgsqlTransaction transaction, Slice slice, CancellationToken token) =>
        transaction.CommitAsync(token);
}

public sealed class ApplySlice(JobStore store) : IStep<Slice>
{
    public async ValueTask<StepResult> ExecuteAsync(StepContext<Slice> context, CancellationToken token)
    {
        var applied = await store.ApplyAsync(context.State, context.Execution.OperationId, token);
        context.ReplaceState(context.State with { Applied = applied });
        return new StepResult.Completed();
    }
}
