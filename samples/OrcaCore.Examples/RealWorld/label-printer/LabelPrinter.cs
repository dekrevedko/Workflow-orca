using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class LabelPrinter
{
    internal static readonly TransientPoolName Printer = TransientPoolName.Create("shipping-printer");

    internal sealed class PrintLabel : IStep<string>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<string> context, CancellationToken token)
        {
            context.ReplaceState($"SHIP-{context.State.ToUpperInvariant()}");
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    public static async Task<string> RunAsync(CancellationToken token)
    {
        var labels = Workflow.Ephemeral<string[]>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string[]>(ids => ids)
            // Several labels can be ready at once. The shared printer admits one at a time.
            .ForEach<string, string, string>(s => s.Value, ForEachOptions.Create(maxItems: 20, maxConcurrency: 3),
                item => item.Item, body => body.Then<PrintLabel>().WithTransientPool(Printer).Return(s => s.Value))
            .WhenAll((_, labels) => labels.Select(label => label.Result).ToArray())
            .End(s => string.Join(",", s.Value))
            .Build();
        return await RunLocal(labels, ["b2", "a1", "c3"], "labels", token);
    }
}
