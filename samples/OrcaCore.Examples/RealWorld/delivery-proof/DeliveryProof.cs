using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Durable.Hosting;
using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class DeliveryProof
{
    // A stable identity lets a replacement worker open a shipment that is already in flight.
    public sealed record Shipment(string Tracking, string? SignedBy = null);
    public sealed record Signature(string Name);
    public static WorkflowEventContract<Signature> Signed { get; } =
        WorkflowEventContract<Signature>.Create(EventName.Create("parcel-signed"), EventContractVersion.Initial);

    public static DurableWorkflowDefinition<string, Shipment> Delivery() =>
        Workflow.Durable<Shipment>(DefinitionId.Parse("8d95d66a-1272-4a85-9bbd-d02d5f49fefa"), DefinitionVersion.Initial)
            .Init<string>(tracking => new Shipment(tracking))
            .Wait(Signed, s => CorrelationId.Create(s.Value.Tracking), TimeSpan.FromHours(48))
            .Then<RecordSignature>()
            .End(s => s.Value, WorkflowOutcomeName.Create("delivered"))
            .Build();

    public sealed class RecordSignature : IStep<Shipment>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<Shipment> context, CancellationToken token)
        {
            var signature = context.ResumedEvent?.GetPayload(Signed) ?? throw new InvalidOperationException("Missing proof.");
            context.ReplaceState(context.State with { SignedBy = signature.Name });
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    public static Task<string> RunAsync(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var shipment = await Start(services, Delivery(), "pkg-42", "ship-42", ct);
        // A carrier callback supplies the signature for this shipment only.
        var ingress = services.GetRequiredService<IWorkflowEventIngress>();
        var proof = WorkflowInboundEvent<Signature>.Create(Signed, EventId.Create("sig-42"), CorrelationId.Create("pkg-42"),
            null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(shipment.InstanceId), new Signature("Lee"));
        var result = await ingress.AcceptAsync(proof, ct);
        if (result is WorkflowEventAcceptanceResult.Rejected rejected)
            throw new InvalidOperationException($"Signature rejected: {rejected.Reason}.");
        var delivered = await shipment.WaitForOutputAsync(ct);
        return $"{delivered.Tracking} signed by {delivered.SignedBy}";
    }, token, services => services.AddTransient<RecordSignature>());
}
