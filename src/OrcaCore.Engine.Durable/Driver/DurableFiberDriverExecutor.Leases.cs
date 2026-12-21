using System.Security.Cryptography;
using System.Text;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Core.Building;
using OrcaCore.Core.Compilation;
using OrcaCore.Core.Execution;

namespace OrcaCore.Engine.Durable.Driver;

internal sealed partial class DurableFiberDriverExecutor<TState>
{
    public bool IsWaitOnlyLease(DurableExecutionEnvelopeV2 envelope, DurableOwnedObligationState lease)
    {
        var binding = envelope.PlanBinding;
        if (binding.CompilerFormatVersion != plan.FormatVersion || binding.CompilerProfileId != plan.CompilerProfileId ||
            binding.PlanFingerprint != plan.Fingerprint || binding.ContractDigest != plan.Contracts.Digest ||
            lease.AuthoredPath is not { } path ||
            lease.ProtectionToken is null || lease.LeasePhase is not (
                nameof(DurableLeaseObligationPhase.Held) or nameof(DurableLeaseObligationPhase.ReviewMarked)))
            return false;

        // A wait alone is insufficient evidence. Match the owner and the exact
        // compiled scope and rule out any possible protected step in that scope.
        var owner = envelope.Fibers.SingleOrDefault(f => f.FiberId == lease.FiberId);
        if (owner is not { AttemptInFlight: false, Blocked.Reason: DurableFiberBlockedReason.Wait } ||
            owner.OwningScopeId != lease.ScopeId) return false;
        var wait = envelope.OwnedObligations.SingleOrDefault(o => o.Kind == DurableOwnedObligationKind.Wait &&
            o.ObligationId == owner.Blocked.ObligationId && o.FiberId == lease.FiberId && o.ScopeId == lease.ScopeId);
        return wait is not null && IsWaitOnlyBody(path, wait, owner.InstructionId);
    }

    private bool IsWaitOnlyBody(string path, DurableOwnedObligationState wait, string next)
    {
        var body = path + "/lease/";
        return plan.Instructions.Any(i => i.Kind == CompiledInstructionKind.AcquireResources && i.Path == path) &&
            plan.Instructions.Any(i => i.Id.Value == wait.InstructionId && i.Kind == CompiledInstructionKind.Wait &&
                i.Path == wait.AuthoredPath && i.NextInstructionId?.Value == next &&
                i.Path.StartsWith(body, StringComparison.Ordinal)) &&
            !plan.Instructions.Any(i => i.Kind == CompiledInstructionKind.Step &&
                i.Path.StartsWith(body, StringComparison.Ordinal));
    }

    private global::OrcaCore.ResourceLeaseRequest ResolveLeaseRequest(
        StructuredExecutionState execution,
        FiberRecord fiber,
        CompiledInstruction instruction,
        TState rootState)
    {
        if (instruction.StaticLeaseRequest is { } staticRequest)
        {
            return staticRequest;
        }

        var selector = instruction.LeaseRequestSelector ??
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                $"Compiled lease '{instruction.Path}' has no request.");
        var state = ResolveFiberState(execution, fiber, rootState);
        return InvokeSelector(selector, state) as global::OrcaCore.ResourceLeaseRequest ??
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.DefinitionException(
                $"Lease selector '{instruction.Path}' returned null.");
    }

    private static IReadOnlyList<ResourcePoolRequirement> NormalizeLeaseRequest(
        global::OrcaCore.ResourceLeaseRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Requirements
            .Select(requirement => new ResourcePoolRequirement(
                requirement.Pool.Value,
                requirement.Units))
            .ToArray();
    }

    private static DurableOwnedObligationState? FindScopedLease(
        FiberRecord fiber,
        IEnumerable<DurableOwnedObligationState> obligations) =>
        obligations.SingleOrDefault(obligation =>
            obligation.Kind == DurableOwnedObligationKind.Resource &&
            obligation.FiberId == fiber.Id.Value &&
            obligation.ProtectionToken is not null &&
            // An exited scope keeps its release or quarantine evidence for recovery.
            obligation.LeasePhase is not (
                nameof(DurableLeaseObligationPhase.Released) or
                nameof(DurableLeaseObligationPhase.CancelledBeforeGrant) or
                nameof(DurableLeaseObligationPhase.Quarantined)));

    private static DurableOwnedObligationState? FindActiveScopedLease(
        FiberRecord fiber, IEnumerable<DurableOwnedObligationState> obligations)
    {
        var lease = FindScopedLease(fiber, obligations);
        return lease?.LeasePhase is nameof(DurableLeaseObligationPhase.Held) or
            nameof(DurableLeaseObligationPhase.ReviewMarked) or nameof(DurableLeaseObligationPhase.AmbiguousHeld)
            ? lease : null;
    }

    private static bool HasRequiredLease(
        CompiledInstruction instruction, FiberRecord fiber, IEnumerable<DurableOwnedObligationState> obligations)
    {
        // Both root and branch compilers lower lease bodies beneath the acquisition path.
        // That path survives even when an older checkpoint has lost the lexical obligation.
        var bodyStart = instruction.Path.LastIndexOf("/lease/", StringComparison.Ordinal);
        if (bodyStart < 0)
        {
            return true;
        }

        var lease = FindActiveScopedLease(fiber, obligations);
        return lease is not null && lease.ScopeId == fiber.OwningScopeId?.Value &&
            instruction.Path.AsSpan(0, bodyStart).SequenceEqual(lease.AuthoredPath.AsSpan());
    }

    private static ResourceLeaseExecutionContext? ResolveLeaseExecutionContext(
        FiberRecord fiber,
        IEnumerable<DurableOwnedObligationState> obligations)
    {
        var lease = FindActiveScopedLease(fiber, obligations);
        return lease is null ? null : StepContextContracts.CreateLease(LeaseProtectionToken.Parse(lease.ProtectionToken!));
    }

    private static string LeaseOccurrenceKey(
        StructuredExecutionState execution,
        FiberRecord fiber,
        CompiledInstruction instruction) =>
        $"{execution.InstanceId.Value:N}|{execution.ContinueAsNewGeneration}|" +
        $"{fiber.Id.Value}|{instruction.Id.Value}|{fiber.LoopIteration}";

    private static string LeaseHolderKey(string occurrenceKey) =>
        $"scope-{Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes($"holder|{occurrenceKey}")))}";

    private static string LeaseProtectionKey(string occurrenceKey) =>
        $"lease-{Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes($"protection|{occurrenceKey}")))}";

    private static WaitId LeaseWaitId(string occurrenceKey)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"wait|{occurrenceKey}"));
        return WaitId.Parse(new Guid(bytes.AsSpan(0, 16)).ToString());
    }

    // Detached obligations are retained after child scopes disappear. Until
    // join, only their own path and its descendants inherit the dependency.
    private static DurableOwnedObligationState? FindUnreleasedPredecessor(
        StructuredExecutionState execution, FiberRecord fiber, List<DurableOwnedObligationState> obligations)
    {
        while (true)
        {
            var pending = obligations.FirstOrDefault(o => o.Kind == DurableOwnedObligationKind.Resource &&
                o.LeasePhase == nameof(DurableLeaseObligationPhase.Quarantined) &&
                (o.DependentFiberId ?? o.FiberId) == fiber.Id.Value);
            if (pending is not null) return pending;
            if (fiber.OwningScopeId is not { } scope) return null;
            fiber = execution.Fibers[execution.Scopes[scope].ParentFiberId];
        }
    }

    private static bool HasCapacityReservingLeaseAncestor(
        StructuredExecutionState execution,
        FiberRecord fiber,
        IEnumerable<DurableOwnedObligationState> obligations)
    {
        var ownerFiberIds = new HashSet<string>(StringComparer.Ordinal) { fiber.Id.Value };
        var scopeId = fiber.OwningScopeId;
        while (scopeId is { } currentScopeId &&
               execution.Scopes.TryGetValue(currentScopeId, out var scope))
        {
            ownerFiberIds.Add(scope.ParentFiberId.Value);
            scopeId = execution.Fibers.TryGetValue(scope.ParentFiberId, out var parent)
                ? parent.OwningScopeId
                : null;
        }

        return obligations.Any(obligation =>
            obligation.Kind == DurableOwnedObligationKind.Resource &&
            obligation.ProtectionToken is not null &&
            ownerFiberIds.Contains(obligation.FiberId) &&
            obligation.LeasePhase is
                nameof(DurableLeaseObligationPhase.PendingCommit) or
                nameof(DurableLeaseObligationPhase.Held) or
                nameof(DurableLeaseObligationPhase.ReviewMarked) or
                nameof(DurableLeaseObligationPhase.AmbiguousHeld));
    }
}
