using System.Buffers;
using System.Text.Json;
using OrcaCore.Abstractions.Serialization;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;

namespace OrcaCore.Engine.Durable.Outbox;

// Product publication metadata is explicit command data, independent of diagnostic observers.
internal sealed record DurableLifecyclePublicationContext(
    StepOperationId? OperationId = null,
    int? AttemptNumber = null,
    CommandId? FailureCommandId = null,
    InstanceId? FailureInstanceId = null,
    string? FailurePath = null,
    string? FailureSummary = null);

internal static class DurableLifecycleOutbox
{
    internal const string Kind = "workflow-lifecycle-v1";
    internal const string PermanentFailureCode = "lifecycle-dispatch-permanent-failure";
    internal const string PermanentFailureDetail = "The internal lifecycle dispatcher reported a permanent failure.";

    internal static IReadOnlyList<OutboxWrite> Create(
        StreamVersion expectedVersion,
        IReadOnlyList<WorkflowEvent> events,
        DurableWorkflowAggregate aggregate,
        IReadOnlyList<ProjectionWrite> projections,
        DurableLifecyclePublicationContext? context)
    {
        var projection = projections.LastOrDefault(write => write.InstanceSnapshot is not null)?.InstanceSnapshot;
        var completed = events.Any(fact => fact is WorkflowCompletedEvent);
        var records = new List<OutboxWrite>();
        for (var index = 0; index < events.Count; index++)
        {
            var fact = events[index];
            if (Describe(fact, completed, context) is not { } description) continue;
            var id = OutboxRecordId.New();
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteNumber("version", 1);
                writer.WriteString("publicationId", id.ToString());
                writer.WriteString("lifecycleName", description.Name);
                writer.WriteString("sourceEventId", fact.EventId.Value);
                writer.WriteString("sourceEventType", WorkflowEventCodec.ToEventType(fact));
                // Count every fact, including facts which do not produce a lifecycle message.
                writer.WriteNumber("sourceStreamVersion", checked(expectedVersion.Value + index + 1));
                writer.WriteNumber("commitStreamVersion", checked(expectedVersion.Value + events.Count));
                writer.WriteString("instanceId", fact.InstanceId.ToString());
                var definitionId = projection?.DefinitionId ?? aggregate.DefinitionId;
                var definitionVersion = projection?.DefinitionVersion ?? aggregate.DefinitionVersion;
                writer.WriteString("definitionId", definitionId?.ToString());
                if (definitionVersion is not null) writer.WriteNumber("definitionVersion", definitionVersion.Value);
                else writer.WriteNull("definitionVersion");
                writer.WriteString("committedStatus", (projection?.Status ?? aggregate.Status)?.ToString());
                writer.WriteString("parentInstanceId", fact.ParentInstanceId?.ToString());
                writer.WriteString("rootInstanceId", fact.RootInstanceId?.ToString());
                writer.WriteString("commandId", fact.CommandId.ToString());
                writer.WriteString("causationId", fact.CausationId.ToString());
                writer.WriteString("occurredAt", fact.OccurredAt.ToUniversalTime());
                writer.WriteString("stepPath", description.Path);
                writer.WriteString("errorSummary", description.Error);
                var step = description.Name is "StepCompleted" or "StepFailed";
                writer.WriteString("stepOperationId", step ? context?.OperationId?.ToString() : null);
                if (step && context?.AttemptNumber is { } attempt) writer.WriteNumber("attemptNumber", attempt);
                else writer.WriteNull("attemptNumber");
                writer.WriteEndObject();
            }
            records.Add(new OutboxWrite(id, Kind, buffer.WrittenSpan.ToArray()));
        }
        return records;
    }

    private static (string Name, string? Path, string? Error)? Describe(
        WorkflowEvent fact, bool completed, DurableLifecyclePublicationContext? context) => fact switch
    {
        WorkflowStartedEvent => ("InstanceStarted", null, null),
        WorkflowCancellationRequestedEvent => ("InstanceCancellationRequested", null, null),
        WorkflowWaitRegisteredEvent or WorkflowTimerScheduledEvent => ("InstanceSuspended", null, null),
        WorkflowWaitMatchedEvent or WorkflowTimerFiredEvent => ("InstanceResumed", null, null),
        WorkflowContinuedAsNewEvent => ("InstanceContinuedAsNew", null, null),
        WorkflowParkedEvent parked => ("InstanceParked", null, parked.ErrorSummary),
        WorkflowUnparkedEvent => ("InstanceUnparked", null, null),
        WorkflowStepCompletedEvent step => ("StepCompleted", step.StepPath, null),
        WorkflowStepFailedEvent step => ("StepFailed", step.StepPath, step.ErrorSummary),
        WorkflowExecutionPositionChangedEvent position when context?.FailureCommandId is { } command &&
            position.CommandId.Equals(command) && position.InstanceId.Equals(context.FailureInstanceId) =>
                ("StepFailed", context.FailurePath, context.FailureSummary),
        WorkflowCompletedEvent => ("InstanceCompleted", null, null),
        WorkflowTerminalEvent { Status: WorkflowInstanceStatus.Completed } when completed => null,
        WorkflowTerminalEvent terminal => terminal.Status switch
        {
            WorkflowInstanceStatus.Completed => ("InstanceCompleted", null, terminal.ErrorSummary),
            WorkflowInstanceStatus.Failed => ("InstanceFailed", null, terminal.ErrorSummary),
            WorkflowInstanceStatus.Cancelled => ("InstanceCancelled", null, terminal.ErrorSummary),
            WorkflowInstanceStatus.Terminated => ("InstanceTerminated", null, terminal.ErrorSummary),
            WorkflowInstanceStatus.TimedOut => ("InstanceTimedOut", null, terminal.ErrorSummary),
            _ => null
        },
        _ => null
    };
}
