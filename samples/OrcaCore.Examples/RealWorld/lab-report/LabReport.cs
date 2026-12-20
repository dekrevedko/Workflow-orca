using OrcaCore.Hosting;
using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Durable.Hosting;
using static OrcaCore.Examples.ExampleHost;

namespace OrcaCore.Examples;

public static class LabReport
{
    private static readonly WorkflowEventContract<string> ReportReady =
        WorkflowEventContract<string>.Create(EventName.Create("report-ready"), EventContractVersion.Initial);

    public class LabMailbox : IWorkflowEventDispatcher
    {
        private readonly ConcurrentDictionary<EventId, string> reports = new();
        public TaskCompletionSource<string> Receipt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ValueTask<WorkflowEventDispatchResult> DispatchAsync(WorkflowOutboundEvent message, CancellationToken token)
        {
            var path = message.GetPayload(ReportReady);
            // Redelivery uses the same event ID, so the mailbox stores one report link.
            var saved = reports.GetOrAdd(message.EventId, path);
            return Acknowledge(saved);
        }

        protected virtual ValueTask<WorkflowEventDispatchResult> Acknowledge(string path)
        {
            Receipt.TrySetResult(path);
            return ValueTask.FromResult<WorkflowEventDispatchResult>(new WorkflowEventDispatchResult.Succeeded());
        }
    }

    public static Task<string> RunAsync(CancellationToken token) => PublishAsync(new LabMailbox(), token);

    public static Task<string> PublishAsync(LabMailbox mailbox, CancellationToken token)
    {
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
}
