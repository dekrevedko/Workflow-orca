using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;

namespace OrcaCore.SampleHost;

internal static class ApprovalExample
{
    private static readonly ResourcePoolName PreparationPool = ResourcePoolName.Create("approval-preparation");
    private static readonly WorkflowEventContract<Approval> ApprovalReceived =
        WorkflowEventContract<Approval>.Create(EventName.Create("approval-received"), EventContractVersion.Initial);
    private static readonly WorkflowEventContract<ApprovalResult> ApprovalCompleted =
        WorkflowEventContract<ApprovalResult>.Create(EventName.Create("approval-completed"), EventContractVersion.Initial);

    private static readonly DurableWorkflowDefinition<ApprovalRequest, ApprovalResult> Definition =
        Workflow.Durable<ApprovalState>(
                DefinitionId.Parse("e5f9c95e-f399-40ca-94f6-02d286d4fa3a"), DefinitionVersion.Initial)
            .Init<ApprovalRequest>(request => new ApprovalState(CorrelationId.Create(request.Order), false))
            .CompleteWithin(TimeSpan.FromMinutes(2))
            .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(PreparationPool)),
                preparation => preparation.Then<PrepareApproval>())
            .Wait(ApprovalReceived, state => state.Value.Correlation)
            .Then<ApplyApproval>()
            .Publish(ApprovalCompleted, state => state.Value.Correlation, Result)
            .End(Result, WorkflowOutcomeName.Create("approved"))
            .Build();

    internal static readonly DurableResourcePoolDefinition Pool =
        DurableResourcePoolDefinition.Create(PreparationPool, capacity: 1, reviewAfter: TimeSpan.FromMinutes(1));

    internal static void Configure(IServiceCollection services, OrcaCoreDurableEngineBuilder catalog)
    {
        services.AddOrcaCoreEventWriter(ApprovalCompleted);
        catalog.AddWorkflow(Definition);
        services.AddTransient<PrepareApproval>();
        services.AddTransient<ApplyApproval>();
        services.AddSingleton<ExampleDispatcher>();
        services.AddSingleton<IWorkflowEventDispatcher>(provider => provider.GetRequiredService<ExampleDispatcher>());
    }

    internal static async Task RunAsync(IHost host, CancellationToken token)
    {
        await host.StartAsync(token);
        try
        {
            var registry = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
            var ingress = host.Services.GetRequiredService<IWorkflowEventIngress>();
            var dispatcher = host.Services.GetRequiredService<ExampleDispatcher>();
            var workflow = registry.GetRequiredHandle(Definition.Reference);
            var first = await workflow.StartOrGetAsync(new ApprovalRequest("order-41"),
                StartIdempotencyKey.Create("order-41"), token);
            var firstHandle = first.GetHandleOrThrow();
            var firstSnapshot = await firstHandle.GetSnapshotAsync(token);
            if (firstSnapshot.Status != WorkflowInstanceStatus.Waiting || firstSnapshot.ActiveWaits.Count != 1)
                throw new InvalidOperationException($"The first order must have one active approval wait. Status {firstSnapshot.Status}. {firstSnapshot.Failure?.Code} {firstSnapshot.Failure?.Message}");

            var second = await workflow.StartOrGetAsync(new ApprovalRequest("order-42"),
                StartIdempotencyKey.Create("order-42"), token);

            // Only the second order receives an approval so far. It can finish because the
            // first order released the one preparation ticket before reaching its event wait.
            await AcceptApprovalAsync(ingress, second.GetHandleOrThrow().InstanceId, "order-42", token);
            var secondOutput = await second.WaitForOutputAsync(token);
            VerifyOutput(secondOutput, await dispatcher.ReadDispatchAsync(token), "order-42");

            await AcceptApprovalAsync(ingress, firstHandle.InstanceId, "order-41", token);
            var firstOutput = await first.WaitForOutputAsync(token);
            VerifyOutput(firstOutput, await dispatcher.ReadDispatchAsync(token), "order-41");
            Console.WriteLine("Approved and dispatched order-42 while order-41 was still waiting, then approved order-41.");
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    private static async Task AcceptApprovalAsync(IWorkflowEventIngress ingress, InstanceId instanceId,
        string order, CancellationToken token)
    {
        var inbound = WorkflowInboundEvent<Approval>.Create(ApprovalReceived, EventId.Create("approve-" + order),
            CorrelationId.Create(order), null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(instanceId),
            new Approval(true));
        if (await ingress.AcceptAsync(inbound, token) is not WorkflowEventAcceptanceResult.Accepted)
            throw new InvalidOperationException($"The host did not accept approval for {order}.");
    }

    private static ApprovalResult Result(ReadOnlyStateSnapshot<ApprovalState> state) => new(state.Value.Correlation.Value);

    private static void VerifyOutput(ApprovalResult output, ApprovalResult dispatched, string order)
    {
        if (output.Order != order || dispatched != output)
            throw new InvalidOperationException($"The output and dispatched approval for {order} must match.");
    }

    private sealed record ApprovalRequest(string Order);
    private sealed record ApprovalState(CorrelationId Correlation, bool Prepared);
    private sealed record Approval(bool Granted);
    private sealed record ApprovalResult(string Order);

    private sealed class PrepareApproval : IStep<ApprovalState>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<ApprovalState> context, CancellationToken cancellationToken)
        {
            context.ReplaceState(context.State with { Prepared = true });
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class ApplyApproval : IStep<ApprovalState>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<ApprovalState> context, CancellationToken cancellationToken)
        {
            if (!context.State.Prepared || context.ResumedEvent?.GetPayload(ApprovalReceived) is not { Granted: true })
                throw new InvalidOperationException("A prepared order requires an approval report.");

            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private sealed class ExampleDispatcher : IWorkflowEventDispatcher
    {
        private readonly Channel<ApprovalResult> dispatches = Channel.CreateUnbounded<ApprovalResult>();

        public async ValueTask<WorkflowEventDispatchResult> DispatchAsync(
            WorkflowOutboundEvent outboundEvent, CancellationToken cancellationToken)
        {
            await dispatches.Writer.WriteAsync(outboundEvent.GetPayload(ApprovalCompleted), cancellationToken);
            return new WorkflowEventDispatchResult.Succeeded();
        }

        internal ValueTask<ApprovalResult> ReadDispatchAsync(CancellationToken token) =>
            dispatches.Reader.ReadAsync(token);
    }
}
