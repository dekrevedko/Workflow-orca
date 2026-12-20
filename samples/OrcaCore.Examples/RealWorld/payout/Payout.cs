using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class Payout
{
    public class Bank
    {
        public ConcurrentDictionary<StepOperationId, int> Transfers { get; } = new();

        // A real bank adapter would pass this key to its payment API.
        public virtual int Transfer(StepOperationId operation, int cents) =>
            Transfers.GetOrAdd(operation, cents);
    }

    private sealed class SendPayout(Bank bank) : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            var amount = bank.Transfer(context.Execution.OperationId, context.State);
            context.ReplaceState(amount);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    public static Task<string> RunAsync(CancellationToken token) => PayAsync(new Bank(), token);

    public static Task<string> PayAsync(Bank bank, CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var payout = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(cents => cents)
            .Then<SendPayout>().WithRetry(2, TimeSpan.FromMilliseconds(50))
            .End(s => s.Value)
            .Build();
        var instance = await Start(services, payout, 17500, "payout-33", ct);
        var cents = await instance.WaitForOutputAsync(ct);
        var ledger = services.GetRequiredService<Bank>().Transfers;
        return $"{ledger.Count} transfer of {cents} cents";
    }, token, services => services.AddSingleton(bank).AddTransient<SendPayout>());
}
