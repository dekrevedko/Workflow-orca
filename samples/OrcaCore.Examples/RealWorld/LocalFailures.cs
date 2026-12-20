namespace OrcaCore.Examples;

public static partial class RealWorldExamples
{
    private static async Task<string> QuoteTimeout(CancellationToken token)
    {
        var quote = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(cents => cents)
            .Then(async (context, attempt) =>
            {
                if (context.Execution.AttemptNumber == 1)
                    await Task.Delay(Timeout.InfiniteTimeSpan, attempt); // Unresponsive primary.
                context.ReplaceState(context.State + 125);
            })
            .WithStepTimeout(TimeSpan.FromMilliseconds(250))
            .WithRetry(2)
            .End(s => $"backup quote {s.Value} cents")
            .Build();
        return await RunLocal(quote, 2500, "quote-12", token);
    }

    private static async Task<string> PickupExpiry(CancellationToken token)
    {
        var scan = WorkflowEventContract.Create(EventName.Create("locker-opened"), EventContractVersion.Initial);
        var pickup = Workflow.Ephemeral<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(locker => locker)
            .CompleteWithin(TimeSpan.FromMilliseconds(250))
            .Wait(scan, s => CorrelationId.Create(s.Value))
            .End(s => s.Value)
            .Build();
        try
        {
            await RunLocal(pickup, "locker-9", "pickup-9", token);
            throw new InvalidOperationException("A scan was required.");
        }
        catch (WorkflowOutputUnavailableException error) when (error.Status == WorkflowInstanceStatus.TimedOut)
        {
            return $"uncollected parcel: {error.Status}";
        }
    }

    private static async Task<string> CancelExport(CancellationToken token)
    {
        var ready = WorkflowEventContract.Create(EventName.Create("archive-ready"), EventContractVersion.Initial);
        var export = Workflow.Ephemeral<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(job => job)
            .Wait(ready, s => CorrelationId.Create(s.Value))
            .End(s => $"{s.Value}.zip")
            .Build();
        await using var provider = Local();
        var workflow = Registry(provider).Register(export).GetHandleOrThrow();
        var job = (await workflow.StartOrGetAsync("audit", StartIdempotencyKey.Create("export-9"), token)).GetHandleOrThrow();
        Require(await job.GetOutputAsync(token) is WorkflowOutputResult<string>.Pending, "Expected a pending export.");
        await job.RequestCancellationAsync(token);
        await job.WaitForSettlementAsync(token);
        Require(await job.GetOutputAsync(token) is WorkflowOutputResult<string>.Unavailable, "Cancelled export produced a file.");
        return $"export {(await job.GetSnapshotAsync(token)).Status}";
    }

    private static async Task<string> StockRetry(CancellationToken token)
    {
        var reserve = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(onHand => onHand)
            .Then(context =>
            {
                context.ReplaceState(context.State - 3);
                if (context.Execution.AttemptNumber == 1)
                    throw new IOException("Lost connection after preparing the reservation.");
                return ValueTask.CompletedTask;
            })
            .WithRetry(2, TimeSpan.FromMilliseconds(20))
            .End(s => $"{s.Value} units left")
            .Build();
        return await RunLocal(reserve, 10, "reserve-3", token);
    }
}
