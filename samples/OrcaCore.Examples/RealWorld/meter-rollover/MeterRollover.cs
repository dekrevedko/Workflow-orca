using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class MeterRollover
{
    private sealed record Meter(string Serial, int Period);

    private sealed class ClosePeriod : IStep<Meter>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<Meter> context, CancellationToken token)
        {
            if (context.ResumedEvent is null) throw new InvalidOperationException("Missing billing signal.");
            context.ReplaceState(context.State with { Period = context.State.Period + 1 });
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private static readonly WorkflowEventContract PeriodClosed = Signal("period-closed");

    public static Task<string> RunAsync(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var billing = Workflow.Durable<Meter>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(serial => new Meter(serial, 1))
            .Wait(PeriodClosed, s => CorrelationId.Create($"{s.Value.Serial}-{s.Value.Period}"))
            .Then<ClosePeriod>()
            // Keep the meter and its new period for the next billing cycle.
            .ContinueAsNew(s => s.Value)
            .Build();
        var workflow = Registry(services).Register(billing).GetHandleOrThrow();
        var instance = (await workflow.StartOrGetAsync("meter-9", StartIdempotencyKey.Create("meter-9"), ct)).GetHandleOrThrow();
        var message = WorkflowInboundEvent.Create(PeriodClosed, EventId.Create("close-1"), CorrelationId.Create("meter-9-1"),
            null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(instance.InstanceId));
        var ingress = services.GetRequiredService<IWorkflowEventIngress>();
        await DeliverAsync(ingress, message, ct);
        while (true)
        {
            var snapshot = await instance.GetSnapshotAsync(ct);
            if (snapshot.ActiveWaits.Any(w => w.CorrelationId?.Value == "meter-9-2")) break;
            if (snapshot.CompletedAt is not null) throw new InvalidOperationException($"Meter stopped: {snapshot.Status}.");
            await Task.Delay(25, ct);
        }
        var next = await instance.GetStateAsync<Meter>(ct);
        await instance.RequestCancellationAsync(ct);
        return $"{next.Serial} waiting for period {next.Period}";
    }, token, services => services.AddOrcaCoreEventReader(PeriodClosed).AddTransient<ClosePeriod>());
}
