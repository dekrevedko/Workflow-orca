using System.Text.Json;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using static OrcaCore.Providers.SqlServer.Internal.SqlServerWorkflowStateEngine;
using static OrcaCore.Providers.SqlServer.Internal.WorkflowRecord;

namespace OrcaCore.Providers.SqlServer.Internal.Conversion;

internal static partial class LegacyWorkflow
{
    // Independently fold the persisted facts. Applications need not be installed at cutover.
    // Only compare a lagging checkpoint with facts through that exact position.
    private static void VerifyLineage(StateSnapshot state)
    {
        var bindings = state.StartIdempotency.ToLookup(x => x.InstanceId);
        var schedules = state.Timers.ToDictionary(x => x.Request.TimerId, x => x.Request);
        var checkpoints = state.Checkpoints.ToDictionary(x => x.InstanceId);
        var summaries = state.Summaries.ToDictionary(x => x.InstanceId);
        var last = new Dictionary<InstanceId, WorkflowProjectionSnapshot>();
        foreach (var operation in state.Projections)
        {
            if (operation.InstanceSnapshot is not { } projection) continue;
            Require(operation.InstanceId.Equals(projection.InstanceId), "projection owner");
            last[operation.InstanceId] = projection;
        }
        foreach (var (id, summary) in summaries)
        {
            if (!last.TryGetValue(id, out var prior)) continue;
            // Archive and stuck state can be set independently by maintenance.
            Require(prior.DefinitionId.Equals(summary.DefinitionId) && prior.DefinitionVersion.Equals(summary.DefinitionVersion) &&
                prior.Status == summary.Status && prior.StreamVersion == summary.StreamVersion &&
                Json(prior.ActiveWaits) == Json(summary.ActiveWaits), "current projection");
        }

        foreach (var stream in state.Streams)
        {
            var id = stream.InstanceId;
            checkpoints.Remove(id, out var checkpoint);
            summaries.TryGetValue(id, out var summary);
            var waits = new Dictionary<WaitId, WorkflowWaitRegisteredEvent>();
            var timers = new Dictionary<TimerId, WorkflowTimerScheduledEvent>();
            var seen = new HashSet<EventId>();
            var generation = 0;
            WorkflowStartedEvent? start = null;
            WorkflowInstanceStatus? terminal = null;
            var position = 0L;
            if (checkpoint is not null)
            {
                Require(checkpoint.StreamVersion.Value >= 0 && checkpoint.StreamVersion.Value <= stream.Events.Count &&
                    checkpoint.Payload is not null, "checkpoint position");
                if (checkpoint.StreamVersion.Value == 0) CheckPosition(checkpoint);
            }
            foreach (var fact in stream.Events)
            {
                using var payload = JsonDocument.Parse(fact.Payload, Strict);
                var restored = fact.Restore();
                Require(restored.InstanceId.Equals(id) && seen.Add(restored.EventId), "event owner or duplicate identity");
                var canonical = PersistedWorkflowEvent.Capture(restored);
                using var encoded = JsonDocument.Parse(canonical.Payload, Strict);
                Require(canonical.EventType == fact.EventType && JsonElement.DeepEquals(payload.RootElement, encoded.RootElement),
                    "event encoding");
                switch (restored)
                {
                    case WorkflowStartedEvent initial:
                        Require(position == 0 && start is null, "start position");
                        Require(bindings[id].All(b => initial.DefinitionId.Equals(b.DefinitionId) &&
                            initial.DefinitionVersion.Equals(b.DefinitionVersion)), "start definition");
                        start = initial;
                        break;
                    case WorkflowContinuedAsNewEvent rollover:
                        Require(rollover.PreviousStreamVersion.Value == position && rollover.Generation == generation + 1, "generation");
                        generation = rollover.Generation;
                        waits.Clear();
                        // DurableTimerState.ClearGeneration keeps the deadline for the entire instance.
                        foreach (var item in timers.Values.Where(t => t.WakeupName != "workflow-deadline").ToArray())
                            timers.Remove(item.TimerId);
                        terminal = null;
                        break;
                    case WorkflowWaitRegisteredEvent wait: waits.Add(wait.WaitId, wait); break;
                    case WorkflowWaitMatchedEvent match: waits.Remove(match.WaitId); break;
                    case WorkflowWaitCancelledEvent cancel: waits.Remove(cancel.WaitId); break;
                    case WorkflowTimerScheduledEvent timer:
                        Require(timers.TryAdd(timer.TimerId, timer), "duplicate live timer");
                        break;
                    case WorkflowTimerFiredEvent fired: timers.Remove(fired.TimerId); break;
                    case WorkflowTimerCancelledEvent cancel: timers.Remove(cancel.TimerId); break;
                    case WorkflowCompletedEvent: terminal = WorkflowInstanceStatus.Completed; break;
                    case WorkflowTerminalEvent end when InboxStoreRules.IsTerminal(end.Status): terminal = end.Status; break;
                    case WorkflowStepFailedEvent:
                        waits.Clear();
                        timers.Clear();
                        break;
                }
                if (terminal.HasValue)
                {
                    waits.Clear();
                    timers.Clear();
                }
                position++;
                if (position == checkpoint?.StreamVersion.Value) CheckPosition(checkpoint);
                if (position == summary?.StreamVersion && start is not null)
                    Require(start.DefinitionId.Equals(summary.DefinitionId) && start.DefinitionVersion.Equals(summary.DefinitionVersion) &&
                        (terminal is null || terminal == summary.Status), "projected stream");
            }
            // A checkpoint can lag a fire or cancellation in the tail. Only the final
            // live set requires deliverable rows, including across a generation change.
            foreach (var timer in timers.Values)
                Require(schedules.TryGetValue(timer.TimerId, out var schedule) &&
                    id.Equals(schedule.InstanceId) && timer.FireAt == schedule.FireAt &&
                    timer.WakeupName == schedule.WakeupName, "scheduled wake");
            Require(summary?.StreamVersion is not { } version || version >= 0 && version <= position, "summary position");

            void CheckPosition(CheckpointWrite saved)
            {
                Require(generation == saved.ContinueAsNewGeneration &&
                    (terminal is null || saved.Status is null || terminal == saved.Status) &&
                    (start is null || (saved.DefinitionId is null || start.DefinitionId.Equals(saved.DefinitionId)) &&
                        (saved.DefinitionVersion is null || start.DefinitionVersion.Equals(saved.DefinitionVersion))),
                    "checkpoint lineage");
                var runtime = saved.RuntimeState;
                Require(waits.Count == runtime.ActiveWaits.Count && runtime.ActiveWaits.All(w =>
                    waits.TryGetValue(w.WaitId, out var fact) && fact.EventName == w.EventName &&
                    fact.CorrelationId.Equals(w.CorrelationId) && fact.EventContractVersion == w.EventContractVersion &&
                    fact.Mode == w.Mode && fact.BranchId == w.BranchId && fact.WaitSequence == w.WaitSequence &&
                    Equals(fact.FiberId, w.FiberId) && Equals(fact.ScopeId, w.ScopeId) &&
                    Json(fact.Subscription) == Json(w.Subscription) && fact.TimeoutTimerId == w.TimeoutTimerId), "active waits");
                Require(timers.Count == runtime.ActiveTimers.Count && runtime.ActiveTimers.All(t =>
                    timers.TryGetValue(t.TimerId, out var fact) && fact.FireAt == t.FireAt && fact.WakeupName == t.WakeupName &&
                    Equals(fact.FiberId, t.FiberId) && Equals(fact.ScopeId, t.ScopeId)),
                    "active timers");
                if (saved.ContentType != DurableExecutionEnvelopeV2.ContentType) return;
                using var document = JsonDocument.Parse(saved.Payload, Strict);
                var envelope = DurableExecutionEnvelopeV2.Deserialize(saved.Payload);
                Require(envelope.EnvelopeVersion == DurableExecutionEnvelopeV2.CurrentVersion &&
                    envelope.InstanceId.Equals(id) && envelope.ContinueAsNewGeneration == generation &&
                    envelope.PlanBinding.DefinitionId.Equals(saved.DefinitionId) &&
                    envelope.PlanBinding.DefinitionVersion.Equals(saved.DefinitionVersion), "execution envelope");
            }
        }
        Require(checkpoints.Count == 0, "orphan checkpoint");
    }
}
