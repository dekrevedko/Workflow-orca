using OrcaCore.Engine.Durable.Outbox;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using OrcaCore.Abstractions.Diagnostics;
using OrcaCore.Core.Concurrency;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Diagnostics;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Engine.Durable.Execution;

using WorkflowStatus = global::OrcaCore.WorkflowInstanceStatus;

internal sealed partial class DurableCommandProcessor
{
    private const int LifecycleConflictRetryLimit = 3;

    private readonly DurableCommandRuntime runtime;
    private readonly IWorkflowEventStore eventStore;
    private readonly DurableAggregateLoader aggregateLoader;
    private readonly DurableCommitPipeline commitPipeline;
    private readonly IResourcePoolStore? resourcePoolStore;
    private readonly IWorkflowInboxStore? inboxStore;
    private readonly IWorkflowStartIdempotencyStore? startIdempotencyStore;
    private readonly DurableCommandTelemetry telemetry;

    /// <summary>
    /// Initializes a command processor with its own durable command runtime.
    /// </summary>
    /// <param name="eventStore">The durable event store used for command commits.</param>
    /// <param name="resourcePoolStore">The optional durable resource-pool store used by resource commands.</param>
    public DurableCommandProcessor(
        IWorkflowEventStore eventStore,
        IResourcePoolStore? resourcePoolStore = null,
        IWorkflowRuntimeObserver? runtimeObserver = null)
        : this(new DurableCommandRuntime(eventStore, resourcePoolStore), runtimeObserver)
    {
    }

    /// <summary>
    /// Initializes a command processor that uses a shared durable command runtime.
    /// </summary>
    /// <param name="runtime">The shared durable command runtime for the host process.</param>
    public DurableCommandProcessor(
        DurableCommandRuntime runtime,
        IWorkflowRuntimeObserver? runtimeObserver = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);

        this.runtime = runtime;
        telemetry = new DurableCommandTelemetry(runtimeObserver ?? NullWorkflowRuntimeObserver.Instance);
        eventStore = runtime.EventStore;
        aggregateLoader = new DurableAggregateLoader(eventStore);
        resourcePoolStore = runtime.ResourcePoolStore;
        commitPipeline = new DurableCommitPipeline(
            eventStore,
            new DurableCommitMaterializer(() => Definitions?.Contracts is not null),
            new DurableResourcePoolCommitEffects(resourcePoolStore), runtime.Admissions.ObserveTerminal,
            runtime.ContinuationWake, runtime.RetireLocalWaits);
        inboxStore = eventStore as IWorkflowInboxStore;
        startIdempotencyStore = eventStore as IWorkflowStartIdempotencyStore;
    }

    internal Definitions.DurableDefinitionRegistry? Definitions { get; init; }

    internal TimeProvider? DeadlineClock { get; init; }

    internal ValueTask<DateTimeOffset> DecisionTimeAsync(DateTimeOffset fallback, CancellationToken token) =>
        DeadlineClock == TimeProvider.System && runtime.Authority is { } authority
            ? authority.UtcNowAsync(token)
            : ValueTask.FromResult(DeadlineClock?.GetUtcNow() ?? fallback);

    internal int ActiveLaneCount => runtime.ActiveLaneCount;

    internal DurableAdmissionWitnesses Admissions => runtime.Admissions;

    internal DurableCommandRuntime Runtime => runtime;
    internal IWorkflowEventStore EventStore => eventStore;

    internal IDurableResourceLeaseCertificationGate LeaseCertificationGate { get; init; } =
        NullDurableResourceLeaseCertificationGate.Instance;

    internal DurableCommandRuntime.StepCancellationScope? TryEnterStep(InstanceId instanceId, CancellationToken cancellationToken) =>
        runtime.TryEnterStep(instanceId, cancellationToken);

    // Optional provider coordination. A null registration means another host
    // owns physical execution. Admission must still revalidate the stream.
    internal Func<InstanceId, Action<Exception?>, CancellationToken, ValueTask<IAsyncDisposable?>>? TryEnterActivity { get; init; }

    internal async ValueTask<bool> HasRunningStepAsync(InstanceId instanceId, CancellationToken token)
    {
        if (runtime.HasRunningStep(instanceId)) return true;
        if (runtime.Authority is { } authority)
            return await authority.UpdateAuthorityAsync(instanceId.Value,
                (row, now) => row.IsActive(now), token).ConfigureAwait(false);
        if (TryEnterActivity is null) return false;
        await using var probe = await TryEnterActivity(instanceId, static _ => { }, token).ConfigureAwait(false);
        return probe is null;
    }

    internal async Task ValidateResourcePoolsAsync(
        IReadOnlyList<ResourcePoolRequirement> requirements,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        var missing = new List<ResourcePoolName>();
        foreach (var name in requirements
                     .Select(requirement => requirement.PoolName)
                     .Distinct(StringComparer.Ordinal)
                     .OrderBy(name => name, StringComparer.Ordinal))
        {
            if (!(await RequiredResourcePoolStore()
                    .GetPoolAsync(name, cancellationToken)
                    .ConfigureAwait(false)).HasValue)
            {
                missing.Add(ResourcePoolName.Create(name));
            }
        }

        if (missing.Count > 0)
        {
            throw global::OrcaCore.Engine.Durable.Internal.DurableContractAdapter.ResourcePoolsNotConfigured(missing);
        }
    }

    internal async ValueTask<bool> HasReservationToRecoverAsync(DurableResourceLeaseOwner owner,
        IReadOnlyList<ResourcePoolRequirement> requirements, CancellationToken cancellationToken) =>
        resourcePoolStore is IDurableResourceLeaseOwnershipStore ownership
            ? await ownership.HasReservationAsync(owner, cancellationToken).ConfigureAwait(false)
            : await HasGrantedResourceTicketsAsync(owner.InstanceId, owner.HolderKey, requirements, cancellationToken).ConfigureAwait(false);

    internal async Task<bool> HasGrantedResourceTicketsAsync(
        InstanceId instanceId,
        string holderKey,
        IReadOnlyList<ResourcePoolRequirement> requirements,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(instanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(holderKey);
        ArgumentNullException.ThrowIfNull(requirements);

        foreach (var requirement in requirements)
        {
            var snapshot = await RequiredResourcePoolStore()
                .GetPoolAsync(requirement.PoolName, cancellationToken)
                .ConfigureAwait(false);
            if (!snapshot.HasValue ||
                snapshot.Value.HeldTickets
                    .Where(ticket =>
                        ticket.HolderInstanceId.Equals(instanceId) &&
                        string.Equals(ticket.HolderKey, holderKey, StringComparison.Ordinal))
                    .Sum(ticket => ticket.Count) != requirement.Count)
            {
                return false;
            }
        }

        return requirements.Count > 0;
    }

    internal Task<StreamVersion> SettleStoppedReservationsAsync(CheckpointWrite checkpoint, DateTimeOffset now,
        CancellationToken cancellationToken) => resourcePoolStore is IScopedReservationCloser
        ? DurableScopedReservationRecovery.SettleAsync(eventStore, resourcePoolStore, checkpoint, now, cancellationToken)
        : Task.FromResult(checkpoint.StreamVersion);

    internal Task<Option<ResourcePoolReleaseEvidence>> GetResourceReleaseEvidenceAsync(
        LeaseProtectionToken protectionToken,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(protectionToken);
        return RequiredResourcePoolStore().GetReleaseEvidenceAsync(protectionToken, cancellationToken);
    }

    internal Task<Option<LeaseProtectionToken>> GetResourceConfirmationBindingAsync(
        StopConfirmationId confirmationId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(confirmationId);
        return RequiredResourcePoolStore().GetConfirmationBindingAsync(confirmationId, cancellationToken);
    }

    internal async Task<ResourcePoolStopConfirmationStatus> ConfirmAndReleaseResourceHolderAsync(
        ResourcePoolStopConfirmationRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return await RequiredResourcePoolStore()
            .ConfirmAndReleaseAsync(request, cancellationToken)
            .ConfigureAwait(false);
    }

    internal async Task RecoverCommittedScopeExitsAsync(InstanceId instanceId,
        IReadOnlyList<DurableOwnedObligationState> obligations, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (resourcePoolStore is not IScopedReservationCloser closer) return;
        var released = obligations.Where(o => o.Kind == DurableOwnedObligationKind.Resource &&
            o.LeasePhase == nameof(Driver.DurableLeaseObligationPhase.Released) && o.HolderKey is not null &&
            o.ProtectionToken is not null).ToArray();
        if (released.Length == 0) return;
        var pools = await resourcePoolStore.ListPoolsAsync(cancellationToken).ConfigureAwait(false);
        var held = pools.SelectMany(p => p.HeldTickets).Where(t => t.HolderInstanceId.Equals(instanceId))
            .Select(t => t.HolderKey).ToHashSet(StringComparer.Ordinal);
        foreach (var o in released.Where(o => held.Contains(o.HolderKey!)))
            await DurableScopedReservationRecovery.CloseAsync(closer, instanceId, o.HolderKey!,
                LeaseProtectionToken.Parse(o.ProtectionToken!), now, cancellationToken).ConfigureAwait(false);
    }

    internal Task<IReadOnlyList<ResourcePoolSnapshot>> ListResourcePoolsAsync(
        CancellationToken cancellationToken) =>
        RequiredResourcePoolStore().ListPoolsAsync(cancellationToken);

    internal async Task<IReadOnlyList<ResourcePoolTicket>> GetResourceTicketsAsync(
        InstanceId instanceId,
        string holderKey,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(instanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(holderKey);
        return (await RequiredResourcePoolStore()
                .ListPoolsAsync(cancellationToken)
                .ConfigureAwait(false))
            .SelectMany(pool => pool.HeldTickets)
            .Where(ticket =>
                ticket.HolderInstanceId.Equals(instanceId) &&
                string.Equals(ticket.HolderKey, holderKey, StringComparison.Ordinal))
            .OrderBy(ticket => ticket.PoolName, StringComparer.Ordinal)
            .ThenBy(ticket => ticket.ProviderGeneration)
            .ToArray();
    }

    internal async Task<Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        return startIdempotencyStore is null
            ? Option<StartedWorkflowIdempotencyRecord>.None
            : await startIdempotencyStore.GetStartedAsync(idempotencyKey, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<Option<InboxStartIntentRecord>> GetStartIntentAsync(
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        return inboxStore is null
            ? Option<InboxStartIntentRecord>.None
            : await inboxStore.GetStartIntentAsync(idempotencyKey, cancellationToken).ConfigureAwait(false);
    }

    public Task<DurableCommandResult> ProcessAsync(
        StartWorkflowCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunInLaneAsync(
            command.InstanceId,
            async (aggregate, token) => aggregate.DecideStart(command with
            {
                RequestedAt = await DecisionTimeAsync(command.RequestedAt, token).ConfigureAwait(false)
            }, Definitions?.ResolvePlan(command.DefinitionId, command.DefinitionVersion)?.WorkflowTimeout),
            cancellationToken,
            commandType: nameof(StartWorkflowCommand));
    }

    internal Task<DurableCommandResult> ProcessAsync(
        DurableStepCompletedCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunInLaneAsync(
            command.InstanceId,
            aggregate => aggregate.DecideStepCompleted(command),
            cancellationToken,
            expectedVersion: command.ExpectedStreamVersion,
            telemetryContext: new(command.StepOperationId, command.StepAttemptNumber),
            lifecycleContext: new(command.StepOperationId, command.StepAttemptNumber));
    }

    internal Task<DurableCommandResult> ProcessAsync(
        DurableStepFailedCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunInLaneAsync(
            command.InstanceId,
            aggregate => aggregate.DecideStepFailed(command),
            cancellationToken,
            expectedVersion: command.ExpectedStreamVersion,
            telemetryContext: new(command.StepOperationId, command.StepAttemptNumber),
            lifecycleContext: new(command.StepOperationId, command.StepAttemptNumber));
    }

    internal Task<DurableCommandResult> ProcessAsync(
        DurableFiberFailedCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunInLaneAsync(
            command.InstanceId,
            aggregate => aggregate.DecideFiberFailed(command),
            cancellationToken,
            expectedVersion: command.ExpectedStreamVersion,
            telemetryContext: new(command.StepOperationId, command.StepAttemptNumber),
            lifecycleContext: new(command.StepOperationId, command.StepAttemptNumber, command.CommandId, command.InstanceId, command.StepPath, command.ErrorSummary));
    }

    internal Task<DurableCommandResult> ProcessAsync(
        DurableParkCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunInLaneAsync(
            command.InstanceId,
            aggregate => aggregate.DecidePark(command),
            cancellationToken,
            expectedVersion: command.ExpectedStreamVersion);
    }

    internal Task<DurableCommandResult> ProcessAsync(
        DurableUnparkCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunInLaneAsync(
            command.InstanceId,
            aggregate => aggregate.DecideUnpark(command),
            cancellationToken,
            expectedVersion: command.ExpectedStreamVersion);
    }

    internal ValueTask<DateTimeOffset> ContinuationTimeAsync(TimeProvider fallback, CancellationToken token) =>
        runtime.Authority is { } authority
            ? authority.UtcNowAsync(token)
            : ValueTask.FromResult(fallback.GetUtcNow());

    // Attribute only to the reloaded, guarded stream version. A worker can
    // wait for an owner or the local command lane before making this decision.
    internal Task<DurableCommandResult> RecordContinuationFailureAsync(
        InstanceId instanceId, StreamVersion expected, StreamVersion? position, int attempts,
        string error, TimeSpan? retryDelay, TimeProvider fallback, CancellationToken cancellationToken) =>
        RunInLaneAsync(instanceId, async (aggregate, token) =>
        {
            var at = await ContinuationTimeAsync(fallback, token).ConfigureAwait(false);
            return retryDelay is { } delay
                ? aggregate.DecideContinuationAttemptFailed(new DurableContinuationAttemptFailedCommand(
                    CommandId.New(), instanceId, at, error, position, at.Add(delay), expected))
                : aggregate.DecidePark(new DurableParkCommand(CommandId.New(), instanceId, at,
                    DurableParkReason.Poison, $"Continuation advancement failed {attempts} times; last: {error}",
                    attempts, position) { ExpectedStreamVersion = expected });
        }, cancellationToken, expectedVersion: expected);

    internal Task<DurableCommandResult> ProcessAsync(
        DurableContinuationAttemptFailedCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunInLaneAsync(
            command.InstanceId,
            aggregate => aggregate.DecideContinuationAttemptFailed(command),
            cancellationToken,
            expectedVersion: command.ExpectedStreamVersion);
    }

    internal Task<DurableCommandResult> ProcessAsync(
        DurableContinuationAttemptResetCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunInLaneAsync(
            command.InstanceId,
            aggregate => aggregate.DecideContinuationAttemptReset(command),
            cancellationToken,
            expectedVersion: command.ExpectedStreamVersion);
    }

    internal Task<DurableCommandResult> ProcessAsync(
        DurableYieldCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunInLaneAsync(
            command.InstanceId,
            aggregate => aggregate.DecideYield(command) with
            {
                Ordinary = command.Ordinary,
                Local = command.Local,
                Parking = command.Parking is { } wait
                    ? (wait.Id, aggregate.DecideYield(command with { Envelope = wait.Envelope }).Checkpoint!, wait.Visit)
                    : null
            },
            cancellationToken,
            commandType: nameof(DurableYieldCommand),
            expectedVersion: command.ExpectedStreamVersion);
    }

    internal Task<DurableCommandResult> ProcessAsync(
        DurableWaitRegisteredCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunInLaneAsync(
            command.InstanceId,
            aggregate => aggregate.DecideWaitRegistered(command) with { WaitContract = command.WaitContract },
            cancellationToken,
            expectedVersion: command.ExpectedStreamVersion);
    }

    internal Task<DurableCommandResult> ProcessAsync(
        DurableWaitMatchedCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunInLaneAsync(
            command.InstanceId,
            aggregate => aggregate.DecideWaitMatched(command),
            cancellationToken);
    }

    public Task<DurableCommandResult> ProcessAsync(
        ScheduleTimerCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunInLaneAsync(
            command.InstanceId,
            aggregate => aggregate.DecideTimerScheduled(command),
            cancellationToken,
            expectedVersion: command.ExpectedStreamVersion);
    }

    public Task<DurableCommandResult> ProcessAsync(
        FireTimerCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunInLaneAsync(
            command.InstanceId,
            async (aggregate, token) =>
            {
                if (aggregate.TimerState.FindActive(command.TimerId) is { } timer)
                {
                    var expired = await ElectExpiredWorkflowAsync(
                        aggregate, command.CommandId, command.RequestedAt, token).ConfigureAwait(false);
                    if (expired is not null) return expired;
                    var now = await DecisionTimeAsync(command.RequestedAt, token).ConfigureAwait(false);
                    if (now < timer.FireAt)
                        return DurableDecision.Empty with { DeferredReason = "The timer is not due." };
                    return aggregate.DecideTimerFired(command with { RequestedAt = now });
                }

                return DurableDecision.Empty;
            },
            cancellationToken);
    }

    public Task<DurableCommandResult> ProcessAsync(
        AcquireResourcePoolCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunInLaneAsync(
            command.InstanceId,
            async (aggregate, token) =>
            {
                var request = new ResourcePoolAcquireRequest(
                            command.InstanceId,
                            command.HolderKey,
                            command.Requirements,
                            command.RequestedAt,
                            command.ExpiresAt)
                        {
                            FiberId = command.FiberId,
                            ScopeId = command.ScopeId,
                            ProtectionToken = command.LeaseProtectionToken is null
                                ? null
                                : LeaseProtectionToken.Parse(command.LeaseProtectionToken)
                        };
                var pools = RequiredResourcePoolStore();
                var acquired = pools is IDurableResourceLeaseOwnershipStore ownership
                    ? await ownership.AcquireWithProvenanceAsync(request, token).ConfigureAwait(false)
                    : new DurableResourceLeaseAcquireResult(await pools.AcquireAsync(request, token).ConfigureAwait(false), null);
                var acquireResult = acquired.Result;
                if (acquireResult.Status == ResourcePoolAcquireStatus.Granted &&
                    command.LeaseObligationId is not null &&
                    command.LeaseProtectionToken is not null &&
                    command.LeaseFiberOccurrence is not null &&
                    command.LeaseScopeOccurrence is not null)
                {
                    var owner = new DurableResourceLeaseOwner(command.InstanceId, command.LeaseGeneration,
                        command.LeaseObligationId, command.LeaseFiberOccurrence, command.LeaseScopeOccurrence,
                        command.HolderKey, command.LeaseProtectionToken);
                    var proof = acquired.Proof;
                    if (proof is not null && proof.Owner != owner)
                        throw new InvalidOperationException("Resource command conflicts with the committed reservation owner.");
                    if (proof?.WorkflowVersion is { } originalWorkflowVersion)
                        await ReportLeaseBarrierAsync(DurableResourceLeaseCommitBarrier.GovernanceReservationCommitted,
                            proof.Owner.InstanceId, proof.Owner.Generation, proof.Owner.ObligationId,
                            proof.Owner.FiberOccurrence, proof.Owner.ScopeOccurrence, proof.Owner.ProtectionToken,
                            originalWorkflowVersion, proof.Tickets, token, proof.Position).ConfigureAwait(false);
                }

                return aggregate.DecideResourcePoolAcquire(command, acquireResult);
            },
            cancellationToken,
            expectedVersion: command.ExpectedStreamVersion,
            telemetryContext: new(LeaseObligationId: command.LeaseObligationId));
    }

    internal bool UsesSerializedLeaseOwnership => resourcePoolStore is IDurableResourceLeaseOwnershipStore;

    internal ValueTask<DurableResourceLeasePosition?> ReadLeasePositionForCertificationAsync(CancellationToken cancellationToken) =>
        ReferenceEquals(LeaseCertificationGate, NullDurableResourceLeaseCertificationGate.Instance) ||
        resourcePoolStore is not IDurableResourceLeaseOwnershipStore
            ? ValueTask.FromResult<DurableResourceLeasePosition?>(null)
            : ReadPositionCoreAsync(cancellationToken);

    private async ValueTask<DurableResourceLeasePosition?> ReadPositionCoreAsync(CancellationToken cancellationToken) =>
        await ((IDurableResourceLeaseOwnershipStore)resourcePoolStore!).ReadPositionAsync(cancellationToken).ConfigureAwait(false);

    internal ValueTask<DurableResourceLeaseProof?> ReadLeaseReservationAsync(DurableResourceLeaseOwner owner,
        IReadOnlyList<ResourcePoolTicket> tickets, long expectedWorkflowVersion, CancellationToken cancellationToken) =>
        resourcePoolStore is IDurableResourceLeaseOwnershipStore ownership
            ? ownership.ReadReservationAsync(owner, tickets, expectedWorkflowVersion, cancellationToken)
            : ValueTask.FromResult<DurableResourceLeaseProof?>(null);

    internal async ValueTask<bool> ConfirmLeaseOwnershipAsync(DurableResourceLeaseOwner owner, long workflowVersion,
        IReadOnlyList<ResourcePoolTicket> tickets, CancellationToken cancellationToken)
    {
        // Standalone legacy pool fixtures are not selected serialized governance.
        if (resourcePoolStore is not IDurableResourceLeaseOwnershipStore ownership) return true;
        var result = await ownership.ConfirmOwnershipAsync(owner, workflowVersion, tickets, cancellationToken).ConfigureAwait(false);
        if (result is null) return false;
        if (result.Created)
            await ReportLeaseBarrierAsync(DurableResourceLeaseCommitBarrier.GovernanceOwnershipConfirmed,
                owner.InstanceId, owner.Generation, owner.ObligationId, owner.FiberOccurrence, owner.ScopeOccurrence,
                owner.ProtectionToken, result.Proof.WorkflowVersion!.Value, result.Proof.Tickets, cancellationToken,
                result.Proof.Position).ConfigureAwait(false);
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal async ValueTask ReportLeaseBarrierAsync(
        DurableResourceLeaseCommitBarrier barrier,
        InstanceId instanceId,
        int generation,
        string obligationId,
        string fiberOccurrence,
        string scopeOccurrence,
        string protectionToken,
        long workflowVersion,
        IReadOnlyList<ResourcePoolTicket> tickets,
        CancellationToken cancellationToken,
        DurableResourceLeasePosition? position = null)
    {
        if (position is null || ReferenceEquals(LeaseCertificationGate, NullDurableResourceLeaseCertificationGate.Instance)) return;
        var ticketFacts = tickets
            .OrderBy(ticket => ticket.PoolName, StringComparer.Ordinal)
            .ThenBy(ticket => ticket.ProviderGeneration)
            .Select(ticket => new DurableResourceLeaseTicketSnapshot(
                ticket.TicketId.ToString("N"),
                ResourcePoolName.Create(ticket.PoolName),
                ticket.Count,
                ticket.ProviderGeneration,
                ticket.ReviewDeadline ?? DateTimeOffset.MaxValue,
                ticket.ReviewMarked))
            .ToArray();
        await LeaseCertificationGate.OnPostCommitAsync(
            new DurableResourceLeaseCommitBarrierFact(
                barrier,
                position.PartitionId,
                obligationId,
                instanceId,
                generation,
                fiberOccurrence,
                scopeOccurrence,
                LeaseProtectionToken.Parse(protectionToken),
                workflowVersion,
                position.Version,
                ticketFacts),
            cancellationToken).ConfigureAwait(false);
    }

    internal Task<DurableCommandResult> ProcessAsync(
        DurableLeaseStopConfirmedCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunInLaneAsync(
            command.InstanceId,
            aggregate => aggregate.DecideLeaseStopConfirmed(command),
            cancellationToken,
            expectedVersion: command.ExpectedStreamVersion);
    }

    public async Task<DurableCommandResult> ProcessAsync(
        CancelWorkflowCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        for (var attempt = 0; ; attempt++)
        {
            var disposition = DurableLifecycleDisposition.None;
            var result = await RunInLaneAsync(
                command.InstanceId,
                async (aggregate, token) =>
                {
                    if (aggregate.IsTerminal)
                    {
                        disposition = DurableLifecycleDisposition.AlreadyTerminal;
                        return DurableDecision.Empty;
                    }

                    var expired = await ElectExpiredWorkflowAsync(
                        aggregate, command.CommandId, command.RequestedAt, token).ConfigureAwait(false);
                    if (expired is not null)
                    {
                        disposition = DurableLifecycleDisposition.AlreadyTerminal;
                        return expired;
                    }

                    if (aggregate.Status == WorkflowStatus.CancellationRequested)
                    {
                        disposition = DurableLifecycleDisposition.CancellationAlreadyRequested;
                        return DurableDecision.Empty;
                    }

                    disposition = DurableLifecycleDisposition.CancellationRequested;
                    var decision = aggregate.DecideCancel(command);
                    var current = await eventStore.LoadCheckpointAsync(command.InstanceId, token).ConfigureAwait(false);
                    if (!current.HasValue || current.Value.ContentType != DurableExecutionEnvelopeV2.ContentType)
                        return decision;
                    // A committed cancellation request wins admission before cooperative finalization.
                    var payload = AttachCancellationDuties(current.Value, aggregate.StreamVersion, command.RequestedAt);
                    return new DurableDecision(decision.Events, DurableLifecycleCommandHandler.CreateEnvelopeCheckpoint(
                        aggregate, command.InstanceId, decision.Events, payload, aggregate.LastStepPath));
                },
                cancellationToken, control: InstanceControl.Cancellation).ConfigureAwait(false);

            if (result.Outcome == DurableCommandOutcome.Conflict)
            {
                // Only a published fact can answer a duplicate. The intent itself
                // may still be held by a worker between registration and append.
                var current = await aggregateLoader.LoadAsync(command.InstanceId, cancellationToken).ConfigureAwait(false);
                if (current.IsTerminal || current.Status == WorkflowStatus.CancellationRequested)
                    return new DurableCommandResult(DurableCommandOutcome.NoOp, null, current.StreamVersion)
                    {
                        LifecycleDisposition = current.IsTerminal
                            ? DurableLifecycleDisposition.AlreadyTerminal
                            : DurableLifecycleDisposition.CancellationAlreadyRequested
                    };
            }

            if (result.Outcome == DurableCommandOutcome.Conflict &&
                attempt < LifecycleConflictRetryLimit)
            {
                continue;
            }

            if (result.Outcome != DurableCommandOutcome.Conflict &&
                disposition is DurableLifecycleDisposition.CancellationRequested or
                    DurableLifecycleDisposition.CancellationAlreadyRequested)
            {
                runtime.RequestStepCancellation(command.InstanceId);
                if (!await HasRunningStepAsync(command.InstanceId, cancellationToken).ConfigureAwait(false))
                {
                    // Waits, timers, and replacement-host recovery have no
                    // cooperative body to await. Preserve the committed request disposition
                    // for the caller while completing definite cleanup immediately.
                    _ = await FinalizeCancellationAsync(
                        command.InstanceId,
                        command.RequestedAt,
                        cancellationToken).ConfigureAwait(false);
                }
            }

            return result with { LifecycleDisposition = disposition };
        }
    }

    internal Task<DurableCommandResult> FinalizeCancellationAsync(
        InstanceId instanceId,
        DateTimeOffset requestedAt,
        CancellationToken cancellationToken,
        bool physicalReturnPending = false)
    {
        return RunInLaneAsync(
            instanceId,
            async (aggregate, token) =>
            {
                if (aggregate.Status != WorkflowStatus.CancellationRequested)
                {
                    return DurableDecision.Empty;
                }

                var expired = await ElectExpiredWorkflowAsync(
                    aggregate, CommandId.New(), requestedAt, token).ConfigureAwait(false);
                if (expired is not null) return expired;
                if (physicalReturnPending)
                    return DurableDecision.Empty with { DeferredReason = "A cooperative step is still returning." };

                return aggregate.DecideTerminalLifecycle(
                    await CreateTerminalLifecycleCommandAsync(
                            CommandId.New(),
                            instanceId,
                            requestedAt,
                            WorkflowStatus.Cancelled,
                            token)
                        .ConfigureAwait(false));
            },
            cancellationToken);
    }

    internal Task<DurableCommandResult> ProcessAsync(
        DeliverEventCommand command,
        CancellationToken cancellationToken) =>
        ProcessAsync(command, inboxMatch: null, cancellationToken);

    internal Task<DurableCommandResult> ProcessAsync(
        DeliverEventCommand command,
        InboxMatchSnapshot? inboxMatch,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunInLaneAsync(
            command.InstanceId,
            aggregate => aggregate.DecideDeliverEvent(command,
                inboxMatch?.PendingEvent?.Route is { Kind: InboxRouteKinds.SubscriptionTarget } shared
                    ? shared.EventName.Value : null),
            cancellationToken,
            new DurableInboxDelivery(
                command.Envelope.EventId,
                command.EnvelopeFingerprint ?? DurableEventEnvelopeFingerprint.Create(command.Envelope),
                command.Envelope)
            {
                Match = inboxMatch,
                TargetInstanceId = command.InstanceId
            });
    }

    internal Task<DurableCommandResult> ProcessAsync(
        DurableCompleteCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunInLaneAsync(
            command.InstanceId,
            aggregate => aggregate.DecideComplete(command),
            cancellationToken,
            expectedVersion: command.ExpectedStreamVersion);
    }

    internal Task<DurableCommandResult> ProcessAsync(
        DurableFailCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunInLaneAsync(
            command.InstanceId,
            aggregate => aggregate.DecideFail(command),
            cancellationToken,
            expectedVersion: command.ExpectedStreamVersion);
    }

    internal Task<DurableCommandResult> ExpireWorkflowAsync(
        InstanceId instanceId, DateTimeOffset observedAt, CancellationToken token) =>
        RunInLaneAsync(instanceId, async (aggregate, ct) =>
            await ElectExpiredWorkflowAsync(aggregate, CommandId.New(), observedAt, ct).ConfigureAwait(false)
                ?? DurableDecision.Empty, token);

    // A stop can race the deadline wake, including after the wake was consumed by a
    // previous worker. Re-read the persisted deadline inside the serialized decision.
    private async Task<DurableDecision?> ElectExpiredWorkflowAsync(
        DurableWorkflowAggregate aggregate, CommandId commandId, DateTimeOffset requestedAt, CancellationToken token)
    {
        if (aggregate.IsTerminal) return null;
        var checkpoint = await eventStore.LoadCheckpointAsync(aggregate.InstanceId, token).ConfigureAwait(false);
        // Init can outlive its owner before the first checkpoint or timer exists.
        // The original absolute deadline must be readable without installing the definition.
        var due = aggregate.StartWorkflowDeadline;
        if (checkpoint.HasValue)
        {
            if (checkpoint.Value.ContentType != DurableExecutionEnvelopeV2.ContentType) return null;
            var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Value.Payload);
            if (DurableCommitMaterializer.HasPendingFailure(envelope))
                return DurableDecision.Empty with { DeferredReason = "The elected failure is awaiting release evidence." };
            due = envelope.WorkflowDeadline;
        }
        if (DurableInstanceOwner.For(aggregate.InstanceId)?.Grant is
            { StopElected: true, Control: InstanceControl.Cancellation or InstanceControl.Termination }) return null;
        if (due is not { } deadline) return null;

        var now = await DecisionTimeAsync(requestedAt, token).ConfigureAwait(false);
        if (InstanceDecisionOrder.Elect(false, now >= deadline, false, false, false) != InstanceDecision.WorkflowTimeout)
            return null;

        var cleanup = await CreateTerminalLifecycleCommandAsync(
            commandId, aggregate.InstanceId, now, WorkflowStatus.TimedOut, token).ConfigureAwait(false);
        var error = Internal.DurableContractAdapter.WorkflowDeadline(deadline);
        return await DecideTimeoutAsync(aggregate, new DurableTimeoutCommand(
            commandId, aggregate.InstanceId, now, $"{error.Code}: {error.Message}", cleanup.Envelope)
        {
            QueuedResourceCancellations = cleanup.QueuedResourceCancellations
        }, token).ConfigureAwait(false);
    }

    internal Task<DurableCommandResult> ProcessAsync(
        DurableTimeoutCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunInLaneAsync(
            command.InstanceId,
            (aggregate, token) => DecideTimeoutAsync(aggregate, command, token),
            cancellationToken,
            expectedVersion: command.ExpectedStreamVersion);
    }

    private async Task<DurableDecision> DecideTimeoutAsync(
        DurableWorkflowAggregate aggregate, DurableTimeoutCommand command, CancellationToken token)
    {
        if (aggregate.IsTerminal || resourcePoolStore is not IScopedReservationCloser closer ||
            command.Envelope?.ContentType != DurableExecutionEnvelopeV2.ContentType)
            return aggregate.DecideTimeout(command);

        // A durable, elapsed instance deadline remains due across a failed
        // workflow append. Reuse the exact cancellation receipt on retry.
        var envelope = DurableExecutionEnvelopeV2.Deserialize(command.Envelope.Payload);
        var obligations = envelope.OwnedObligations.ToArray();
        var cancelled = new List<DurableQueuedResourceCancellation>();
        for (var i = 0; i < obligations.Length; i++)
        {
            var row = obligations[i];
            if (row.Settlement is not null)
            {
                obligations[i] = row with { LeasePhase = "Released", Settlement = null };
                continue;
            }
            if (row.Kind != DurableOwnedObligationKind.Resource ||
                row.LeasePhase is not ("Queued" or "PendingCommit") ||
                row.HolderKey is null || row.ProtectionToken is null) continue;
            if (!await closer.CancelQueuedAsync(
                    new ResourcePoolReleaseRequest(command.InstanceId, row.HolderKey, command.RequestedAt),
                    LeaseProtectionToken.Parse(row.ProtectionToken), token).ConfigureAwait(false)) continue;
            obligations[i] = row with { LeasePhase = nameof(Driver.DurableLeaseObligationPhase.CancelledBeforeGrant) };
            cancelled.Add(new DurableQueuedResourceCancellation(row.HolderKey, new FiberId(row.FiberId),
                row.ScopeId is null ? null : new ScopeId(row.ScopeId)));
        }

        return aggregate.DecideTimeout(cancelled.Count == 0 && !envelope.OwnedObligations.Any(o => o.Settlement is not null) ? command : command with
        {
            Envelope = envelope with { OwnedObligations = obligations },
            QueuedResourceCancellations = cancelled
        });
    }

    public async Task<DurableCommandResult> ProcessAsync(
        TerminateWorkflowCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        for (var attempt = 0; ; attempt++)
        {
            var disposition = DurableLifecycleDisposition.None;
            var result = await RunInLaneAsync(
                command.InstanceId,
                async (aggregate, token) =>
                {
                    if (aggregate.IsTerminal)
                    {
                        disposition = DurableLifecycleDisposition.AlreadyTerminal;
                        return DurableDecision.Empty;
                    }

                    var expired = await ElectExpiredWorkflowAsync(
                        aggregate, command.CommandId, command.RequestedAt, token).ConfigureAwait(false);
                    if (expired is not null)
                    {
                        disposition = DurableLifecycleDisposition.AlreadyTerminal;
                        return expired;
                    }

                    disposition = DurableLifecycleDisposition.Terminated;
                    return aggregate.DecideTerminalLifecycle(
                        await CreateTerminalLifecycleCommandAsync(
                                command.CommandId,
                                command.InstanceId,
                                command.RequestedAt,
                                WorkflowStatus.Terminated,
                                token)
                            .ConfigureAwait(false));
                },
                cancellationToken, control: InstanceControl.Termination).ConfigureAwait(false);

            if (result.Outcome == DurableCommandOutcome.Conflict &&
                attempt < LifecycleConflictRetryLimit)
            {
                continue;
            }

            return result with { LifecycleDisposition = disposition };
        }
    }

    public Task<DurableCommandResult> ProcessAsync(
        ContinueAsNewCommand command,
        CancellationToken cancellationToken) =>
        ProcessAsync(command, null, cancellationToken);

    internal Task<DurableCommandResult> ProcessAsync(
        ContinueAsNewCommand command,
        WaitId? consumedWaitId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        return RunInLaneAsync(
            command.InstanceId,
            aggregate => aggregate.DecideContinueAsNew(command, consumedWaitId),
            cancellationToken,
            expectedVersion: command.ExpectedStreamVersion);
    }

    internal Task<DurableCommandResult> EvictIdleAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken)
    {
        return RunInLaneAsync(
            instanceId,
            aggregate => aggregate.Snapshot.Status is null
                ? DurableDecision.Empty
                : new DurableDecision([], null, true),
            cancellationToken);
    }

    private async Task<DurableCommandResult> RunInLaneAsync(
        InstanceId instanceId,
        Func<DurableWorkflowAggregate, DurableDecision> decide,
        CancellationToken cancellationToken,
        DurableInboxDelivery? inboxDelivery = null,
        string commandType = "DurableCommand",
        StreamVersion? expectedVersion = null,
        WorkflowRuntimeTelemetryContext? telemetryContext = null,
        DurableLifecyclePublicationContext? lifecycleContext = null)
    {
        return await RunInLaneAsync(
            instanceId,
            (aggregate, _) => Task.FromResult(decide(aggregate)),
            cancellationToken,
            inboxDelivery,
            commandType,
            expectedVersion,
            telemetryContext,
            lifecycleContext).ConfigureAwait(false);
    }

    private async Task<DurableTerminalLifecycleCommand> CreateTerminalLifecycleCommandAsync(
        CommandId commandId,
        InstanceId instanceId,
        DateTimeOffset requestedAt,
        WorkflowStatus status,
        CancellationToken cancellationToken)
    {
        var checkpoint = await eventStore
            .LoadCheckpointAsync(instanceId, cancellationToken)
            .ConfigureAwait(false);
        if (!checkpoint.HasValue ||
            !string.Equals(
                checkpoint.Value.ContentType,
                DurableExecutionEnvelopeV2.ContentType,
                StringComparison.Ordinal))
        {
            return new DurableTerminalLifecycleCommand(
                commandId,
                instanceId,
                requestedAt,
                status,
                Envelope: null);
        }

        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Value.Payload);
        var binding = envelope.PlanBinding;
        var executor = Definitions?.ResolveExecutor(binding.DefinitionId, binding.DefinitionVersion, binding.PlanFingerprint, binding.ContractDigest);
        var preserveHolderKeys = new HashSet<string>(StringComparer.Ordinal);
        var queuedCancellations = new List<DurableQueuedResourceCancellation>();
        var obligations = envelope.OwnedObligations
            .Where(obligation => obligation.Kind == DurableOwnedObligationKind.Resource)
            .Select(obligation =>
            {
                if (string.IsNullOrWhiteSpace(obligation.HolderKey))
                {
                    return obligation;
                }

                if (obligation.LeasePhase is nameof(Driver.DurableLeaseObligationPhase.Queued)
                    or nameof(Driver.DurableLeaseObligationPhase.PendingCommit))
                {
                    if (obligation.ProtectionToken is not null && resourcePoolStore is IScopedReservationCloser)
                    {
                        // Publish the release from the governance receipt, including when no ticket was journalled.
                        preserveHolderKeys.Add(obligation.HolderKey);
                        return obligation;
                    }
                    queuedCancellations.Add(new DurableQueuedResourceCancellation(
                        obligation.HolderKey,
                        new FiberId(obligation.FiberId),
                        obligation.ScopeId is null ? null : new ScopeId(obligation.ScopeId)));
                    // Governance decides whether reservation or cancellation won.
                    return obligation;
                }

                if (obligation.Settlement is not null ||
                    status == WorkflowStatus.Cancelled && !UsesSerializedLeaseOwnership &&
                    (executor?.IsWaitOnlyLease(envelope, obligation) == true ||
                     executor is null && Definitions?.Contracts?.Set is { } contracts &&
                     DurableWaitPayloadProof.CanReleaseWaitOnlyLease(contracts, checkpoint.Value, envelope, obligation)))
                    return obligation with
                    {
                        LeasePhase = nameof(Driver.DurableLeaseObligationPhase.Released),
                        Settlement = null,
                        AcceptedConfirmationId = null
                    };

                if (obligation.LeasePhase is
                    nameof(Driver.DurableLeaseObligationPhase.Held) or
                    nameof(Driver.DurableLeaseObligationPhase.ReviewMarked) or
                    nameof(Driver.DurableLeaseObligationPhase.AmbiguousHeld))
                {
                    preserveHolderKeys.Add(obligation.HolderKey);
                    return obligation with
                    {
                        LeasePhase = nameof(Driver.DurableLeaseObligationPhase.Quarantined),
                        LeaseQuarantinedAt = requestedAt
                    };
                }

                if (obligation.LeasePhase is
                    nameof(Driver.DurableLeaseObligationPhase.Quarantined) or
                    nameof(Driver.DurableLeaseObligationPhase.LeaseLost))
                {
                    preserveHolderKeys.Add(obligation.HolderKey);
                }

                return obligation;
            })
            .ToArray();

        return new DurableTerminalLifecycleCommand(
            commandId,
            instanceId,
            requestedAt,
            status,
            envelope with { OwnedObligations = obligations })
        {
            PreserveResourceHolderKeys = preserveHolderKeys,
            QueuedResourceCancellations = queuedCancellations
        };
    }

    private async Task<DurableCommandResult> RunInLaneAsync(
        InstanceId instanceId,
        Func<DurableWorkflowAggregate, CancellationToken, Task<DurableDecision>> decide,
        CancellationToken cancellationToken,
        DurableInboxDelivery? inboxDelivery = null,
        string commandType = "DurableCommand",
        StreamVersion? expectedVersion = null,
        WorkflowRuntimeTelemetryContext? telemetryContext = null,
        DurableLifecyclePublicationContext? lifecycleContext = null,
        InstanceControl control = InstanceControl.None)
    {
        return await runtime.RunAsync(
            instanceId,
            token => ProcessCoreAsync(
                instanceId,
                decide,
                token,
                inboxDelivery,
                commandType,
                expectedVersion,
                telemetryContext,
                lifecycleContext),
            cancellationToken, control, inboxHandoff: inboxDelivery is not null).ConfigureAwait(false);
    }

    private async Task<DurableCommandResult> ProcessCoreAsync(
        InstanceId instanceId,
        Func<DurableWorkflowAggregate, CancellationToken, Task<DurableDecision>> decide,
        CancellationToken cancellationToken,
        DurableInboxDelivery? inboxDelivery,
        string commandType,
        StreamVersion? expectedVersion = null,
        WorkflowRuntimeTelemetryContext? telemetryContext = null,
        DurableLifecyclePublicationContext? lifecycleContext = null)
    {
        var stopwatch = Stopwatch.StartNew();
        using var activity = OrcaCoreDurableDiagnostics.ActivitySource.StartActivity(
            OrcaCoreDiagnostics.CommandProcessActivity);
        activity?.SetTag(OrcaCoreDiagnostics.CommandTypeKey, commandType);
        activity?.SetTag(OrcaCoreDiagnostics.InstanceIdKey, instanceId.ToString());

        try
        {
            // Stage 1: inbox preflight â€” a duplicate or discarded delivery completes without
            // touching the aggregate.
            var inboxRecord = await LoadInboxRecordAsync(
                    instanceId,
                    inboxDelivery,
                    cancellationToken)
                .ConfigureAwait(false);
            if (InboxEnvelopeConflict(inboxRecord, inboxDelivery) is { } envelopeConflict)
            {
                return await CompleteWithoutCommitAsync(
                    instanceId,
                    envelopeConflict,
                    inboxDelivery?.EventId,
                    commandType,
                    stopwatch,
                    activity,
                    inboxDuplicate: false,
                    cancellationToken).ConfigureAwait(false);
            }

            var inboxState = InboxState(inboxRecord);
            if (DurableInboxPreflight.TryCreateResult(inboxState) is { } preflightResult)
            {
                return await CompleteWithoutCommitAsync(
                    instanceId,
                    preflightResult,
                    inboxDelivery?.EventId,
                    commandType,
                    stopwatch,
                    activity,
                    // A matched record is internal work on an accepted envelope.
                    // Losing that race is not another inbound delivery.
                    inboxDelivery?.Match is null && IsInboxDuplicate(inboxState),
                    cancellationToken).ConfigureAwait(false);
            }

            // Stage 2: load and guard the optimistic stream version.
            var loaded = await aggregateLoader.LoadCommandStateAsync(instanceId, cancellationToken).ConfigureAwait(false);
            var aggregate = loaded.Aggregate;
            if (aggregate.IsTerminal) runtime.Admissions.ObserveTerminal(instanceId);
            if (GuardExpectedVersion(aggregate, expectedVersion) is { } conflictResult)
            {
                return await CompleteWithoutCommitAsync(
                    instanceId,
                    conflictResult,
                    inboxDelivery?.EventId,
                    commandType,
                    stopwatch,
                    activity,
                    inboxDuplicate: false,
                    cancellationToken).ConfigureAwait(false);
            }

            // Stage 3: decide and commit (one atomic durable commit per command).
            var activeWaitsById = aggregate.Snapshot.ActiveWaits.ToDictionary(wait => wait.WaitId);
            var decision = DurableInstanceOwner.For(instanceId) is { } owner &&
                !await owner.VerifyInheritedPositionAsync(loaded.Checkpoint.HasValue ? loaded.Checkpoint.Value : null,
                    cancellationToken).ConfigureAwait(false)
                ? DurableDecision.Empty with { DeferredReason = "Protected checkpoint evidence is inconsistent." }
                : await decide(aggregate, cancellationToken).ConfigureAwait(false);
            if (decision.Events.OfType<WorkflowTerminalEvent>().LastOrDefault() is
                { Status: WorkflowStatus.Cancelled or WorkflowStatus.Terminated or WorkflowStatus.TimedOut } stop &&
                !await SettleControlAsync(loaded, stop.Status, cancellationToken).ConfigureAwait(false))
                decision = DurableDecision.Empty with { DeferredReason = "Protected disposition is still pending." };

            if (inboxDelivery is not null && Definitions?.Contracts is not null &&
                decision.Events.OfType<WorkflowWaitMatchedEvent>().FirstOrDefault() is { } matched &&
                !DurableWaitPayloadProof.CanMatch(Definitions, loaded, matched, inboxDelivery.Envelope))
                return await CompleteWithoutCommitAsync(instanceId,
                    new DurableCommandResult(DurableCommandOutcome.Conflict,
                        "No matching reader for the persisted wait proof.", aggregate.StreamVersion),
                    inboxDelivery.EventId, commandType, stopwatch, activity, inboxDuplicate: false, cancellationToken)
                    .ConfigureAwait(false);

            if (decision.DeferredReason is { } reason)
                return await CompleteWithoutCommitAsync(instanceId,
                    new DurableCommandResult(DurableCommandOutcome.Conflict, reason, aggregate.StreamVersion),
                    inboxDelivery?.EventId, commandType, stopwatch, activity, inboxDuplicate: false, cancellationToken)
                    .ConfigureAwait(false);

            // A selector, merge or serialization can span the deadline even when
            // the turn began in budget. Fence the prepared command and reload the
            // last committed state for timeout. The store repeats this at append.
            if (expectedVersion is not null && decision.Events.FirstOrDefault() is { } first &&
                !decision.Events.OfType<WorkflowTerminalEvent>().Any(e => e.Status == WorkflowStatus.TimedOut) &&
                aggregate.TimerState.ActiveTimers.FirstOrDefault(t => t.WakeupName == DurableTimerState.WorkflowDeadlineWakeup)
                    is { } wake &&
                wake.FireAt <= await DecisionTimeAsync(first.OccurredAt, cancellationToken).ConfigureAwait(false))
            {
                var persisted = await eventStore.LoadCheckpointAsync(instanceId, cancellationToken).ConfigureAwait(false);
                if (persisted.HasValue && persisted.Value.ContentType == DurableExecutionEnvelopeV2.ContentType &&
                    !DurableCommitMaterializer.HasPendingFailure(DurableExecutionEnvelopeV2.Deserialize(persisted.Value.Payload)))
                    return await CompleteWithoutCommitAsync(instanceId,
                        new DurableCommandResult(DurableCommandOutcome.Conflict, "A workflow deadline is due.", aggregate.StreamVersion),
                        inboxDelivery?.EventId, commandType, stopwatch, activity, inboxDuplicate: false, cancellationToken)
                        .ConfigureAwait(false);
            }

            var providerCommitAttempted = HasProviderCommit(decision, inboxDelivery);
            var providerName = DurableCommandTelemetry.ProviderName(eventStore);
            var providerCommitStopwatch = Stopwatch.StartNew();
            DurableCommandResult result;
            try
            {
                result = await CommitWithTelemetryAsync(
                        instanceId,
                        aggregate,
                        decision,
                        inboxDelivery,
                        providerCommitAttempted,
                        providerName,
                        cancellationToken,
                        lifecycleContext)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (
                providerCommitAttempted &&
                (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
            {
                providerCommitStopwatch.Stop();
                await telemetry.ObserveProviderCommitFailedAsync(
                    instanceId,
                    commandType,
                    providerName,
                    aggregate.StreamVersion,
                    providerCommitStopwatch.Elapsed,
                    exception,
                    cancellationToken).ConfigureAwait(false);
                throw;
            }
            if (result.Outcome == DurableCommandOutcome.Committed && decision.Events.Any(
                    entry => entry is WorkflowTerminalEvent { Status: WorkflowStatus.TimedOut or WorkflowStatus.Terminated }))
                runtime.RequestStepCancellation(instanceId, forced: true);
            providerCommitStopwatch.Stop();
            stopwatch.Stop();
            activity?.SetTag(OrcaCoreDiagnostics.CommandOutcomeKey, result.Outcome.ToString());
            activity?.SetTag("stream.version", result.StreamVersion.Value);

            // Stage 4: derive post-commit observed state and emit observations.
            var observed = DeriveObservedState(aggregate, decision, result, activity);
            var eventObservations = result.Outcome is DurableCommandOutcome.Committed
                ? DurableCommandTelemetry.CreateEventObservations(
                    decision.Events,
                    observed.DefinitionId,
                    activeWaitsById,
                    stopwatch.Elapsed,
                    telemetryContext)
                : [];
            DurableCommandTelemetry.RecordEventSpans(eventObservations, instanceId);
            DurableCommandTelemetry.RecordStepSpans(eventObservations, instanceId);

            return await telemetry.ObserveCommandCompletedAsync(
                instanceId,
                result,
                decision.Events.Count,
                decision.Checkpoint is not null,
                inboxDelivery?.EventId,
                cancellationToken,
                commandType,
                observed.DefinitionId,
                observed.DefinitionVersion,
                observed.Status,
                stopwatch.Elapsed,
                eventObservations,
                providerCommitAttempted,
                providerName,
                providerCommitStopwatch.Elapsed,
                expectedStreamVersion: aggregate.StreamVersion,
                inboxDuplicate: false)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.AddException(ex);
            throw;
        }
    }

    /// <summary>
    /// Completes a command that never reached the commit stage (inbox preflight hit or
    /// optimistic-version conflict): stops timing, tags the outcome, and observes it with
    /// zero events and no checkpoint.
    /// </summary>
    private async Task<DurableCommandResult> CompleteWithoutCommitAsync(
        InstanceId instanceId,
        DurableCommandResult result,
        EventId? inboxEventId,
        string commandType,
        Stopwatch stopwatch,
        Activity? activity,
        bool inboxDuplicate,
        CancellationToken cancellationToken)
    {
        stopwatch.Stop();
        activity?.SetTag(OrcaCoreDiagnostics.CommandOutcomeKey, result.Outcome.ToString());
        return await telemetry.ObserveCommandCompletedAsync(
            instanceId,
            result,
            eventCount: 0,
            checkpointWritten: false,
            inboxEventId,
            cancellationToken,
            commandType,
            definitionId: null,
            definitionVersion: null,
            status: null,
            stopwatch.Elapsed,
            inboxDuplicate: inboxDuplicate)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Rejects a command decided against a stale read: another mutator moved the stream past
    /// the version the driver observed. Rejecting here keeps committed transitions
    /// exactly-once (DU-022). Returns null when the stream is at the expected version.
    /// </summary>
    private static DurableCommandResult? GuardExpectedVersion(
        DurableWorkflowAggregate aggregate,
        StreamVersion? expectedVersion)
    {
        if (expectedVersion is not { } requiredVersion || aggregate.StreamVersion == requiredVersion)
        {
            return null;
        }

        return new DurableCommandResult(
            DurableCommandOutcome.Conflict,
            $"Expected stream version {requiredVersion.Value} but found {aggregate.StreamVersion.Value}.",
            aggregate.StreamVersion);
    }

    /// <summary>
    /// Derives the definition/status the observer should see: the committed projection
    /// snapshot when the commit landed, otherwise the aggregate's decision-time view; tags
    /// the command activity with whichever won.
    /// </summary>
    private static ObservedInstanceState DeriveObservedState(
        DurableWorkflowAggregate aggregate,
        DurableDecision decision,
        DurableCommandResult result,
        Activity? activity)
    {
        var aggregateSnapshot = aggregate.Snapshot;
        var committedSnapshot = result.Outcome == DurableCommandOutcome.Committed
            ? aggregate
                .CreateProjectionWrites(decision.Events)
                .Select(write => write.InstanceSnapshot)
                .FirstOrDefault(snapshot => snapshot is not null)
            : null;
        var observed = new ObservedInstanceState(
            committedSnapshot?.DefinitionId ?? aggregateSnapshot.DefinitionId,
            committedSnapshot?.DefinitionVersion ?? aggregateSnapshot.DefinitionVersion,
            committedSnapshot?.Status ?? aggregateSnapshot.Status);

        if (observed.DefinitionId is { } definitionId)
        {
            activity?.SetTag(OrcaCoreDiagnostics.DefinitionIdKey, definitionId.ToString());
        }

        if (observed.DefinitionVersion is { } definitionVersion)
        {
            activity?.SetTag(OrcaCoreDiagnostics.DefinitionVersionKey, definitionVersion.ToString());
        }

        if (observed.Status is { } status)
        {
            activity?.SetTag(OrcaCoreDiagnostics.StatusKey, status.ToString());
        }

        return observed;
    }

    private readonly record struct ObservedInstanceState(
        DefinitionId? DefinitionId,
        DefinitionVersion? DefinitionVersion,
        WorkflowStatus? Status);

    private async Task<DurableCommandResult> CommitWithTelemetryAsync(
        InstanceId instanceId,
        DurableWorkflowAggregate aggregate,
        DurableDecision decision,
        DurableInboxDelivery? inboxDelivery,
        bool providerCommitAttempted,
        string providerName,
        CancellationToken cancellationToken,
        DurableLifecyclePublicationContext? lifecycleContext)
    {
        if (!providerCommitAttempted)
        {
            return await commitPipeline
                .CommitAsync(instanceId, aggregate, decision, inboxDelivery, cancellationToken, lifecycleContext)
                .ConfigureAwait(false);
        }

        using var activity = OrcaCoreDurableDiagnostics.ActivitySource.StartActivity(
            OrcaCoreDiagnostics.ProviderCommitActivity);
        activity?.SetTag(OrcaCoreDiagnostics.ProviderNameKey, providerName);
        activity?.SetTag(OrcaCoreDiagnostics.ProviderOperationKey, OrcaCoreDiagnostics.AppendProviderOperation);
        activity?.SetTag(OrcaCoreDiagnostics.InstanceIdKey, instanceId.ToString());

        try
        {
            var result = await commitPipeline
                .CommitAsync(instanceId, aggregate, decision, inboxDelivery, cancellationToken, lifecycleContext)
                .ConfigureAwait(false);
            activity?.SetTag(OrcaCoreDiagnostics.CommandOutcomeKey, result.Outcome.ToString());
            activity?.SetTag(OrcaCoreDiagnostics.StreamVersionKey, result.StreamVersion.Value);
            if (result.Outcome is DurableCommandOutcome.Conflict)
            {
                activity?.SetStatus(ActivityStatusCode.Error, result.Message);
            }

            return result;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            activity?.AddException(ex);
            throw;
        }
    }

    private static bool HasProviderCommit(DurableDecision decision, DurableInboxDelivery? inboxDelivery)
    {
        return decision.Events.Count > 0 || decision.Checkpoint is not null || inboxDelivery is not null;
    }

    private static bool IsInboxDuplicate(Option<InboxRecordState> inboxState)
    {
        return inboxState.HasValue &&
            inboxState.Value is InboxRecordState.Applied
                or InboxRecordState.DuplicateIgnored
                or InboxRecordState.DiscardedOnResume;
    }

    private static DurableCommandResult? InboxEnvelopeConflict(
        Option<InboxRecord> inboxRecord,
        DurableInboxDelivery? inboxDelivery)
    {
        if (!inboxRecord.HasValue || inboxDelivery is not { } delivery ||
            string.Equals(
                inboxRecord.Value.EnvelopeFingerprint,
                delivery.EnvelopeFingerprint,
                StringComparison.Ordinal))
        {
            return null;
        }

        return new DurableCommandResult(
            DurableCommandOutcome.Conflict,
            "The event identity is already bound to a different durable envelope.",
            StreamVersion.Empty);
    }

    private static Option<InboxRecordState> InboxState(Option<InboxRecord> inboxRecord)
    {
        return inboxRecord.HasValue
            ? Option<InboxRecordState>.Some(inboxRecord.Value.State)
            : Option<InboxRecordState>.None;
    }

    private async Task<Option<InboxRecord>> LoadInboxRecordAsync(
        InstanceId instanceId,
        DurableInboxDelivery? inboxDelivery,
        CancellationToken cancellationToken)
    {
        if (inboxDelivery is not { } delivery)
        {
            return Option<InboxRecord>.None;
        }

        return await RequiredInboxStore()
            .GetAsync(instanceId, delivery.EventId, cancellationToken)
            .ConfigureAwait(false);
    }

    private IWorkflowInboxStore RequiredInboxStore()
    {
        return inboxStore ?? throw new InvalidOperationException(
            "Durable event delivery requires an inbox-capable provider.");
    }

    private IResourcePoolStore RequiredResourcePoolStore()
    {
        return resourcePoolStore ?? throw new InvalidOperationException(
            "Durable resource-pool acquisition requires a resource-pool-capable provider.");
    }

}

internal enum DurableCommandOutcome
{
    Committed,
    Conflict,
    Evicted,
    Poisoned,
    NoOp
}

internal sealed record DurableCommandResult(
    DurableCommandOutcome Outcome,
    string? Message,
    StreamVersion StreamVersion,
    bool Evicted = false)
{
    internal OrdinaryWait? Parked { get; init; }
    internal DurableLifecycleDisposition LifecycleDisposition { get; init; }
    internal DurableCommandConflict Conflict { get; init; }
}

internal enum DurableCommandConflict
{
    Unspecified,
    OwnerUnavailable,
    OwnerRetired
}

internal enum DurableLifecycleDisposition
{
    None,
    CancellationRequested,
    CancellationAlreadyRequested,
    Terminated,
    AlreadyTerminal
}
