using System.Globalization;
using System.Text;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Execution;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Execution;

namespace OrcaCore.Engine.Durable.Driver;

internal sealed partial class DurableFiberDriverExecutor<TState>
{
    private static DurableAdmissionWitnesses.Coordinate AdmissionCoordinate(
        StructuredExecutionState execution, FiberRecord fiber, CompiledInstruction instruction,
        DurableOwnedObligationState lease)
    {
        // Length-prefixed canonical values avoid delimiter ambiguity and reflection/AOT metadata.
        // ReviewMarked and phase are mutable observations, not a different admitted occurrence.
        var identity = new StringBuilder();
        void Add(object? value)
        {
            var text = value is DateTimeOffset instant ? instant.UtcDateTime.ToString("O", CultureInfo.InvariantCulture)
                : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            identity.Append(text.Length).Append(':').Append(text);
        }
        Add(execution.ContinueAsNewGeneration); Add(fiber.Id.Value); Add(fiber.OwningScopeId?.Value);
        Add(instruction.Id.Value); Add(instruction.Path); Add(fiber.LoopIteration);
        // Eligibility and admission share the retry ordinal. Without a step timeout both also
        // have a null deadline, so distinguish the two transitions explicitly.
        Add(fiber.LogicalOperationKey); Add(fiber.RetryAttempt); Add(fiber.AttemptInFlight); Add(fiber.TimeoutDeadline);
        Add(lease.ObligationId); Add(lease.FiberId); Add(lease.ScopeId); Add(lease.InstructionId);
        Add(lease.AuthoredPath); Add(lease.HolderKey); Add(lease.ProtectionToken);
        Add(lease.RegistrationSequence); Add(lease.AcceptedConfirmationId);
        Add(lease.LeaseRequirements.Count);
        foreach (var row in lease.LeaseRequirements.OrderBy(row => row.PoolName, StringComparer.Ordinal).ThenBy(row => row.Count))
        { Add(row.PoolName); Add(row.Count); }
        Add(lease.LeaseTickets.Count);
        foreach (var row in lease.LeaseTickets.OrderBy(row => row.PoolName, StringComparer.Ordinal).ThenBy(row => row.TicketId, StringComparer.Ordinal))
        { Add(row.TicketId); Add(row.PoolName); Add(row.Units); Add(row.ProviderGeneration); Add(row.ReviewDeadline); }
        return new(execution.InstanceId, fiber.Id.Value, identity.ToString());
    }
    private static DurableSegmentResult LocalAdmissionBusy() => new(
        DurableSegmentOutcome.BudgetExhausted, "A local admission or physical invocation still owns this coordinate.", CommittedProgress: false);

    private async Task<DurableSegmentResult> CommitRecoveredAmbiguityAsync(
        DurableDriverContext context, StructuredExecutionState execution, FiberRecord fiber,
        CompiledInstruction instruction, TState state, List<DurableOwnedObligationState> obligations,
        DurableOwnedObligationState lease, StreamVersion expectedW, CancellationToken cancellationToken)
    {
        obligations[obligations.IndexOf(lease)] = lease with { LeasePhase = nameof(DurableLeaseObligationPhase.AmbiguousHeld) };
        var result = await context.ObserveCommitAsync(context.Processor.ProcessAsync(
            new DurableYieldCommand(OrcaCore.Abstractions.Ids.CommandId.New(), context.InstanceId,
                context.TimeProvider.GetUtcNow(), instruction.Path + ":recovered-attempt",
                BuildEnvelope(context, execution, state, obligations)) { ExpectedStreamVersion = expectedW }, cancellationToken)).ConfigureAwait(false);
        return result.Outcome == DurableCommandOutcome.Committed ? DurableSegmentResult.PolicyBoundary : Conflict(result);
    }
}
