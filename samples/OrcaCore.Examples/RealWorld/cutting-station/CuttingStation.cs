using Microsoft.Extensions.DependencyInjection;
using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class CuttingStation
{
    internal static readonly ResourcePoolName Cutter = ResourcePoolName.Create("laser-cutter");

    private sealed class CutSheet : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            if (context.ResourceLease is null) throw new InvalidOperationException("Machine requires an active lease.");
            context.ReplaceState(context.State / 30);
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    public static Task<string> RunAsync(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var cut = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(lengthCm => lengthCm)
            // Hold the shared cutter only while the sheet is being cut.
            .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Cutter)),
                scope => scope.Then<CutSheet>())
            .End(s => s.Value)
            .Build();
        var first = await Start(services, cut, 125, "sheet-1", ct);
        var second = await Start(services, cut, 95, "sheet-2", ct);
        return $"panels {await first.WaitForOutputAsync(ct)} + {await second.WaitForOutputAsync(ct)}";
    }, token, services => services.AddTransient<CutSheet>());
}
