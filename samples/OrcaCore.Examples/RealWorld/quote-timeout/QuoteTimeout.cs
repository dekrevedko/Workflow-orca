using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class QuoteTimeout
{
    public static async Task<string> RunAsync(CancellationToken token)
    {
        var quote = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(cents => cents)
            .Then(async (context, attempt) =>
            {
                if (context.Execution.AttemptNumber == 1)
                    await Task.Delay(Timeout.InfiniteTimeSpan, attempt); // Unresponsive primary.
                context.ReplaceState(context.State + 125);
            })
            // Limit each lookup separately so the backup has its own time budget.
            .WithStepTimeout(TimeSpan.FromMilliseconds(250))
            .WithRetry(2)
            .End(s => $"backup quote {s.Value} cents")
            .Build();
        return await RunLocal(quote, 2500, "quote-12", token);
    }
}
