using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Engine.Durable.Execution;
using DurableWorkflowEvent = OrcaCore.Abstractions.Durable.WorkflowEvent;

namespace OrcaCore.Abstractions.Providers.Dag.Internal;

internal sealed record DagDuty(Guid OutboxId, string Kind, Guid InstanceId, byte[] Payload, string State,
    Guid? RecipientHostId = null, Guid? SubscriptionId = null);

internal sealed record DagChildEvidence(IReadOnlyList<DurableWorkflowEvent> Events, CheckpointWrite? Checkpoint);

// These independent facts may veto repair, never supply an input to replay. The caller
// compares the full inventory with protected evidence under the provider's exclusion.
internal static class DagRunRepairRules
{
    private const string Start = "dag-child-start-v1";
    private const string Join = "dag-child-join-v1";
    private const string Cancel = "dag-child-cancel-v1";

    internal static bool Consistent(DagRunSnapshotV1 run, IReadOnlyList<DagDuty> duties,
        IReadOnlyDictionary<Guid, DagChildEvidence> children)
    {
        try
        {
            var ids = new HashSet<Guid>();
            var signals = new Dictionary<(int Ordinal, string Kind), string>();
            foreach (var duty in duties)
            {
                if (duty.OutboxId == Guid.Empty || !ids.Add(duty.OutboxId) ||
                    duty.State is not ("Pending" or "Retryable" or "Dispatched" or "Poisoned")) return false;

                // Ready hints can be coalesced or retired. A child signal is a separate obligation.
                if (duty.Kind == DagRunStoreRules.ReadyKind)
                {
                    if (!ValidNotice(run, duty)) return false;
                    continue;
                }
                if (duty.Kind is not (Start or Join or Cancel) ||
                    duty.RecipientHostId is not null || duty.SubscriptionId is not null ||
                    duty.State == "Poisoned" && run.State != DagRunStateV1.IntegrityFault) return false;
                using var json = JsonDocument.Parse(duty.Payload);
                var ordinal = json.RootElement.GetProperty("ordinal").GetInt32();
                var canonical = FormattableString.Invariant(
                    $"{{\"version\":1,\"runId\":\"{run.RunId:D}\",\"ordinal\":{ordinal}}}");
                if ((uint)ordinal >= (uint)run.Nodes.Count || run.Nodes[ordinal].ChildInstanceId is not { } child ||
                    !Encoding.UTF8.GetBytes(canonical).AsSpan().SequenceEqual(duty.Payload) ||
                    duty.InstanceId != (duty.Kind == Join ? child.Value : run.RunId) ||
                    !signals.TryAdd((ordinal, duty.Kind), duty.State)) return false;
            }

            var bound = new HashSet<Guid>();
            foreach (var node in run.Nodes)
            {
                if (node.ChildInstanceId is not { } child) continue;
                if (!bound.Add(child.Value) || child.Value == run.RunId) return false;
                var definition = run.Graph.Nodes[node.Ordinal];
                var role = FormattableString.Invariant(
                    $"workflow:{definition.Workflow.DefinitionId}:{definition.Workflow.DefinitionVersion.Value}");
                if (node.Input is null || definition.InputContractKey != role + ":input" ||
                    definition.OutputContractKey is { } output && output != role + ":output") return false;

                var start = signals.GetValueOrDefault((node.Ordinal, Start));
                var join = signals.GetValueOrDefault((node.Ordinal, Join));
                var cancel = signals.GetValueOrDefault((node.Ordinal, Cancel));
                var joining = node.State is DagNodeStateV1.StartAuthorized or DagNodeStateV1.CancellationRequested;
                var cancelling = node.State == DagNodeStateV1.CancellationRequested;
                if (cancel is not null && run.State is not (DagRunStateV1.CancellationRequested or
                        DagRunStateV1.Cancelled or DagRunStateV1.IntegrityFault)) return false;

                if (!children.TryGetValue(child.Value, out var evidence))
                {
                    if (!joining || !Outstanding(start) || join is not null ||
                        cancelling && !Outstanding(cancel)) return false;
                    continue;
                }

                if (!Bound(run, node, evidence, out var terminal, out var cancellation)) return false;
                if (terminal is null)
                {
                    if (!joining || join is not null || cancelling && cancellation is null && !Outstanding(cancel))
                        return false;
                    continue;
                }
                if (joining)
                {
                    if (!Outstanding(join) || cancellation == DurableCancellationOrigin.LegacyUnknown && cancelling)
                        return false;
                }
                else if (!MatchesJoined(node, terminal.Value, cancellation)) return false;
            }

            return children.Keys.All(bound.Contains);
        }
        catch (Exception error) when (DagRunHistoryVerifier.Malformed(error))
        {
            return false;
        }
    }

    private static bool ValidNotice(DagRunSnapshotV1 run, DagDuty duty)
    {
        if (duty.InstanceId != run.RunId || duty.RecipientHostId == Guid.Empty || duty.SubscriptionId == Guid.Empty ||
            duty.RecipientHostId.HasValue != duty.SubscriptionId.HasValue) return false;
        using var json = JsonDocument.Parse(duty.Payload);
        var version = json.RootElement.GetProperty("version").GetInt64();
        if (version < 1 || version > run.StreamVersion.Value) return false;
        // Coalescing can replace the payload in an older slot without replacing its ID.
        var subscription = duty.SubscriptionId is { } id ? $"\"{id:D}\"" : "null";
        var canonical = FormattableString.Invariant(
            $"{{\"runId\":\"{run.RunId:D}\",\"version\":{version},\"subscriptionId\":{subscription}}}");
        return Encoding.UTF8.GetBytes(canonical).AsSpan().SequenceEqual(duty.Payload);
    }

    private static bool Outstanding(string? state) => state is "Pending" or "Retryable" or "Poisoned";

    private static bool Bound(DagRunSnapshotV1 run, DagRunNodeStateV1 node, DagChildEvidence child,
        out WorkflowInstanceStatus? terminal, out DurableCancellationOrigin? cancellation)
    {
        terminal = null;
        cancellation = null;
        var id = node.ChildInstanceId!;
        var definition = run.Graph.Nodes[node.Ordinal];
        var binding = definition.Workflow;
        var input = node.Input!;
        if (child.Events.FirstOrDefault() is not WorkflowStartedEvent start ||
            start.DefinitionId != binding.DefinitionId || start.DefinitionVersion != binding.DefinitionVersion ||
            start.IdempotencyKey is not null || string.IsNullOrWhiteSpace(start.DefinitionFingerprint) ||
            string.IsNullOrWhiteSpace(start.ContractDigest) || string.IsNullOrWhiteSpace(start.InputSchemaDigest) ||
            start.InputContentType != input.CodecFormat || start.InputFingerprint != input.Fingerprint ||
            start.InputPayload is not { } payload || !payload.AsSpan().SequenceEqual(input.Bytes)) return false;

        // Persisted DefinitionFingerprint.ForDagChild recipe, without resolving an installed definition.
        var proof = $"orcacore-dag-child-binding-v1\n{start.DefinitionFingerprint}\n{start.ContractDigest}\n";
        if (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(proof))) != binding.Fingerprint) return false;
        for (var index = 0; index < child.Events.Count; index++)
        {
            var fact = child.Events[index];
            // V1 wait, step and successful completion facts may omit lineage. Admission and
            // cancellation always carry it, and any supplied lineage must match the run.
            var lineageRequired = fact is WorkflowStartedEvent or WorkflowCancellationRequestedEvent or
                WorkflowTerminalEvent { Status: WorkflowInstanceStatus.Cancelled };
            if (fact.InstanceId.Value != id.Value || index > 0 && fact is WorkflowStartedEvent ||
                terminal is not null || (lineageRequired || fact.ParentInstanceId is not null ||
                    fact.RootInstanceId is not null) &&
                (fact.ParentInstanceId?.Value != run.RunId || fact.RootInstanceId?.Value != run.RunId)) return false;
            switch (fact)
            {
                case WorkflowCancellationRequestedEvent request:
                    if (cancellation is not null || request.CausationId.Value != request.CommandId.Value) return false;
                    cancellation = DurableCancellationIdentity.Read(id, request.CommandId);
                    if (cancellation == DurableCancellationOrigin.OwningDag &&
                        run.State is not (DagRunStateV1.CancellationRequested or DagRunStateV1.Cancelled or
                            DagRunStateV1.IntegrityFault)) return false;
                    break;
                case WorkflowCompletedEvent:
                    if (index + 1 >= child.Events.Count ||
                        child.Events[index + 1] is not WorkflowTerminalEvent { Status: WorkflowInstanceStatus.Completed } done ||
                        done.CommandId != fact.CommandId) return false;
                    break;
                case WorkflowTerminalEvent end:
                    if (end.Status is not (WorkflowInstanceStatus.Completed or WorkflowInstanceStatus.Cancelled or
                        WorkflowInstanceStatus.Failed or WorkflowInstanceStatus.Terminated or WorkflowInstanceStatus.TimedOut) ||
                        end.Status == WorkflowInstanceStatus.Completed && child.Events[index - 1] is not WorkflowCompletedEvent ||
                        end.Status == WorkflowInstanceStatus.Cancelled &&
                        (cancellation is null || end.CausationId.Value != end.CommandId.Value)) return false;
                    terminal = end.Status;
                    break;
            }
        }

        if (child.Checkpoint is not { } checkpoint)
            return terminal != WorkflowInstanceStatus.Completed &&
                   child.Events.All(fact => fact is WorkflowStartedEvent or WorkflowTerminalEvent or
                       WorkflowCancellationRequestedEvent);

        if (checkpoint.InstanceId.Value != id.Value || checkpoint.StreamVersion.Value < 1 ||
            checkpoint.StreamVersion.Value > child.Events.Count || checkpoint.ParentInstanceId?.Value != run.RunId ||
            checkpoint.RootInstanceId?.Value != run.RunId || checkpoint.DefinitionId != start.DefinitionId ||
            checkpoint.DefinitionVersion != start.DefinitionVersion ||
            checkpoint.ContentType != DurableExecutionEnvelopeV2.ContentType) return false;
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        if (envelope.EnvelopeVersion != DurableExecutionEnvelopeV2.CurrentVersion || envelope.InstanceId.Value != id.Value ||
            envelope.PlanBinding.DefinitionId != start.DefinitionId ||
            envelope.PlanBinding.DefinitionVersion != start.DefinitionVersion ||
            envelope.PlanBinding.PlanFingerprint != start.DefinitionFingerprint ||
            envelope.StateContentType != start.InputContentType ||
            envelope.PlanBinding.ContractDigest != start.ContractDigest ||
            envelope.PlanBinding.ProtectedPolicyDigest != start.ProtectedPolicyDigest) return false;

        if (checkpoint.Status is WorkflowInstanceStatus.Completed or WorkflowInstanceStatus.Cancelled or
                WorkflowInstanceStatus.Failed or WorkflowInstanceStatus.Terminated or WorkflowInstanceStatus.TimedOut &&
            (checkpoint.Status != terminal || checkpoint.StreamVersion.Value != child.Events.Count)) return false;
        if (terminal != WorkflowInstanceStatus.Completed) return true;
        if (checkpoint.StreamVersion.Value != child.Events.Count || checkpoint.Status != terminal) return false;
        if (definition.OutputContractKey is null) return node.Output is null;
        return envelope.Output is { Payload: { } bytes, SchemaIdentity.Length: > 0, TypeName.Length: > 0 } &&
               (node.State != DagNodeStateV1.Succeeded ||
                node.Output is { } value && value.Bytes.AsSpan().SequenceEqual(bytes));
    }

    private static bool MatchesJoined(DagRunNodeStateV1 node, WorkflowInstanceStatus terminal,
        DurableCancellationOrigin? cancellation) => terminal switch
    {
        WorkflowInstanceStatus.Completed => node.State == DagNodeStateV1.Succeeded,
        WorkflowInstanceStatus.Cancelled => node.State == DagNodeStateV1.Cancelled
            ? cancellation is DurableCancellationOrigin.OwningDag or DurableCancellationOrigin.LegacyUnknown
            : cancellation is DurableCancellationOrigin.Independent or DurableCancellationOrigin.LegacyUnknown &&
              node.State == DagNodeStateV1.Failed && node.FailureCode == "CHILD_CANCELLED",
        WorkflowInstanceStatus.Failed => node.State == DagNodeStateV1.Failed && node.FailureCode == "CHILD_FAILED",
        WorkflowInstanceStatus.Terminated => node.State == DagNodeStateV1.Failed && node.FailureCode == "CHILD_TERMINATED",
        WorkflowInstanceStatus.TimedOut => node.State == DagNodeStateV1.Failed && node.FailureCode == "CHILD_TIMED_OUT",
        _ => false
    };
}
