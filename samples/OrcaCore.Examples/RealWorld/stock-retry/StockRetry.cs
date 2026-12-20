using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class StockRetry
{
    public static async Task<string> RunAsync(CancellationToken token)
    {
        var reserve = Workflow.Ephemeral<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(onHand => onHand)
            .Then(context =>
            {
                // The engine commits this change only if the attempt succeeds.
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
