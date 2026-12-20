using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;

namespace OrcaCore.Examples;

public static partial class RealWorldExamples
{
    private static WorkflowEventContract Signal(string name) =>
        WorkflowEventContract.Create(EventName.Create(name), EventContractVersion.Initial);

    private static readonly WorkflowEventContract CustomsCleared = Signal("customs-cleared");

    private static Task<string> Customs(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var release = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(container => container)
            .Wait(CustomsCleared, s => CorrelationId.Create(s.Value))
            .End(s => $"release {s.Value}")
            .Build();
        var workflow = Registry(services).Register(release).GetHandleOrThrow();
        var early = WorkflowInboundEvent.Create(CustomsCleared, EventId.Create("clear-38"), CorrelationId.Create("box-38"),
            null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Correlation(release.DefinitionId));
        var ingress = services.GetRequiredService<IWorkflowEventIngress>();
        Require(await ingress.AcceptAsync(early, ct) is WorkflowEventAcceptanceResult.Accepted, "Early clearance rejected.");
        var start = await workflow.StartOrGetAsync("box-38", StartIdempotencyKey.Create("manifest-38"), ct);
        return await start.WaitForOutputAsync(ct);
    }, token, services => services.AddOrcaCoreEventReader(CustomsCleared));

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

    private static Task<string> DeliveryProof(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var shipment = await Start(services, Delivery(), "pkg-42", "ship-42", ct);
        using var client = new CancellationTokenSource();
        var pending = shipment.WaitForOutputAsync(client.Token);
        client.Cancel();
        try
        {
            await pending;
            throw new InvalidOperationException("Missing signature.");
        }
        catch (OperationCanceledException) when (client.IsCancellationRequested) { }

        var snapshot = await shipment.GetSnapshotAsync(ct);
        Require(snapshot.ActiveWaits.Single().Deadline.HasValue, "Client disconnect removed the signature deadline.");
        var ingress = services.GetRequiredService<IWorkflowEventIngress>();
        var proof = WorkflowInboundEvent<Signature>.Create(Signed, EventId.Create("sig-42"), CorrelationId.Create("pkg-42"),
            null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(shipment.InstanceId), new Signature("Lee"));
        Require(await ingress.AcceptAsync(proof, ct) is WorkflowEventAcceptanceResult.Accepted, "Signature rejected.");
        Require(await ingress.AcceptAsync(proof, ct) is WorkflowEventAcceptanceResult.Duplicate, "Signature applied twice.");
        var delivered = await shipment.WaitForOutputAsync(ct);
        return $"{delivered.Tracking} signed by {delivered.SignedBy}";
    }, token, services => services.AddTransient<RecordSignature>());

    private static readonly WorkflowEventContract<string> ReportReady =
        WorkflowEventContract<string>.Create(EventName.Create("report-ready"), EventContractVersion.Initial);

    private sealed class LabMailbox : IWorkflowEventDispatcher
    {
        private readonly ConcurrentDictionary<EventId, string> reports = new();
        public TaskCompletionSource<string> Receipt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<WorkflowEventDispatchResult> DispatchAsync(WorkflowOutboundEvent message, CancellationToken token)
        {
            var path = message.GetPayload(ReportReady);
            if (reports.TryAdd(message.EventId, path))
            {
                // The receiver saved the report link, but its first acknowledgement was lost.
                return ValueTask.FromResult<WorkflowEventDispatchResult>(new WorkflowEventDispatchResult.RetryableFailure(
                    WorkflowEventDispatchFailure.Create("ack-lost")));
            }
            Require(reports.Count == 1 && reports[message.EventId] == path, "Report changed on redelivery.");
            Receipt.TrySetResult(path);
            return ValueTask.FromResult<WorkflowEventDispatchResult>(new WorkflowEventDispatchResult.Succeeded());
        }
    }

    private static Task<string> LabReport(CancellationToken token)
    {
        var mailbox = new LabMailbox();
        return WithWorker(async (services, ct) =>
        {
            var notify = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
                .Init<string>(batch => batch)
                .Publish(ReportReady, s => CorrelationId.Create(s.Value), s => $"reports/{s.Value}.pdf")
                .End(s => s.Value)
                .Build();
            var report = await Start(services, notify, "batch-8", "lab-8", ct);
            var batch = await report.WaitForOutputAsync(ct);
            var path = await mailbox.Receipt.Task.WaitAsync(ct);
            return $"{batch} dispatched {path}";
        }, token, services => services.AddOrcaCoreEventWriter(ReportReady).AddSingleton<IWorkflowEventDispatcher>(mailbox));
    }

    private static readonly WorkflowEventContract ReleaseApproved = Signal("release-approved");

    private static Task<string> StopDeployment(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var deployment = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(version => version)
            .Wait(ReleaseApproved, s => CorrelationId.Create(s.Value))
            .End(s => $"deployed {s.Value}")
            .Build();
        var release = await Start(services, deployment, "v17", "deploy-17", ct);
        Require(await release.TerminateAsync(ct) == WorkflowTerminationStatus.Terminated, "Release was already terminal.");
        var late = WorkflowInboundEvent.Create(ReleaseApproved, EventId.Create("approve-17"), CorrelationId.Create("v17"),
            null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(release.InstanceId));
        var result = await services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(late, ct);
        Require(result is WorkflowEventAcceptanceResult.Rejected { Reason: WorkflowEventAcceptanceRejection.DirectInstanceTerminal },
            "Late approval was not rejected as terminal.");
        return $"release {(await release.GetSnapshotAsync(ct)).Status}, late approval rejected";
    }, token, services => services.AddOrcaCoreEventReader(ReleaseApproved));

    private static readonly WorkflowEventContract LotRecalled = Signal("lot-recalled");

    private static Task<string> LotRecall(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var watch = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(lot => lot)
            .Wait(LotRecalled, s => CorrelationId.Create(s.Value))
            .End(s => $"quarantine {s.Value}")
            .Build();
        var target = await Start(services, watch, "lot-6", "watch-6", ct);
        var other = await Start(services, watch, "lot-7", "watch-7", ct);
        var recall = WorkflowInboundEvent.Create(LotRecalled, EventId.Create("recall-6"), CorrelationId.Create("lot-6"),
            null, DateTimeOffset.UtcNow, new WorkflowEventRoute.DefinitionFanout(watch.DefinitionId));
        var ingress = services.GetRequiredService<IWorkflowEventIngress>();
        Require(await ingress.AcceptAsync(recall, ct) is WorkflowEventAcceptanceResult.Accepted, "Recall rejected.");
        var decision = await target.WaitForOutputAsync(ct);
        Require((await other.GetSnapshotAsync(ct)).Status == WorkflowInstanceStatus.Waiting, "Wrong lot recalled.");
        await other.RequestCancellationAsync(ct);
        return $"{decision}, lot-7 unaffected";
    }, token, services => services.AddOrcaCoreEventReader(LotRecalled));

    private static readonly WorkflowEventContract FreezerAlarm = Signal("freezer-alarm");

    private static Task<string> OpenTicket(CancellationToken token) => WithWorker(async (services, ct) =>
    {
        var incident = Workflow.Durable<string>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<string>(site => site)
            .Wait(FreezerAlarm, s => CorrelationId.Create(s.Value))
            .End(s => $"page maintenance at {s.Value}")
            .Build();
        var handle = Registry(services).Register(incident).GetHandleOrThrow();
        var key = StartIdempotencyKey.Create("alarm-4");
        var message = WorkflowInboundEvent.Create(FreezerAlarm, EventId.Create("alert-4"), CorrelationId.Create("store-4"),
            null, DateTimeOffset.UtcNow, new WorkflowEventRoute.StartOrDeliver<string>(
                incident.DefinitionId, incident.DefinitionVersion, key, "store-4"));
        var ingress = services.GetRequiredService<IWorkflowEventIngress>();
        Require(await ingress.AcceptAsync(message, ct) is WorkflowEventAcceptanceResult.Accepted, "Alarm rejected.");
        var ticket = await handle.StartOrGetAsync("store-4", key, ct);
        Require(ticket is WorkflowStartResult<WorkflowInstanceHandle<string>>.Accepted { WasExisting: true },
            "Alarm did not create a ticket.");
        return await ticket.WaitForOutputAsync(ct);
    }, token, services => services.AddOrcaCoreEventReader(FreezerAlarm));
}
