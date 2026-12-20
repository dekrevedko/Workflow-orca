using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class PaymentReminder
{
    public static Task<string> RunAsync(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var reminder = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(invoice => invoice)
            .Delay(TimeSpan.FromMilliseconds(200)) // Compressed grace period.
            .End(s => $"remind {s.Value}")
            .Build();
        var pending = await Start(services, reminder, "invoice-37", "grace-37", ct);
        return await pending.WaitForOutputAsync(ct);
    }, token);
}
