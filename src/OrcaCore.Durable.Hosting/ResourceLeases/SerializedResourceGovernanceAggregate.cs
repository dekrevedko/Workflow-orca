using System.Security.Cryptography;
using System.Text.Json;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

namespace OrcaCore.Hosting.ResourceLeases;

/// <summary>
/// Serializes every durable resource-pool mutation through the provider-owned
/// expected-version governance stream. The persisted record is a complete
/// detached aggregate state, so acquisition, direct transfer, resize debt,
/// review marks, and management projections cannot drift across stores.
/// </summary>
internal sealed partial class SerializedResourceGovernanceAggregate(
    IDurableResourceGovernanceStore store,
    DurableResourcePoolOptions options,
    IWorkflowEventStore? workflows = null,
    TimeProvider? clock = null,
    IDurableResourceLeaseCertificationGate? promotionGate = null,
    ScopedReservationPromotionQueue? promotionQueue = null,
    IInstanceAuthorityStore? authorityPort = null) :
    IResourcePoolStore, IScopedReservationCloser, IDurableResourceLeaseOwnershipStore, IProtectedLeaseCloser
{
    string IDurableResourceLeaseOwnershipStore.Partition => options.PartitionId.Value;
    IInstanceAuthorityStore? IDurableResourceLeaseOwnershipStore.Authority => authorityPort ?? workflows as IInstanceAuthorityStore;

    private const int MaxConflictRetries = 32;
    private const string StateCommitted = "state-committed";
    private static readonly JsonSerializerOptions RecoveryJson = new()
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    private readonly DurableResourcePoolDefinition[] configuredPools =
        ValidateAndCopyOptions(options);
    private int initialized;

    // A single decoded snapshot per aggregate. Documents are private and updated
    // by copy, never in place. The provider still selects and verifies every head.
    private readonly Lock decodeGate = new();
    private string? decodedChecksum;
    private LoadedGovernanceState decodedState;

    internal async ValueTask InitializeAsync(CancellationToken cancellationToken = default)
    {
        for (var retry = 0; retry < MaxConflictRetries; retry++)
        {
            var (version, state) = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
            if (version != 0)
            {
                ValidateCreationAgreement(state);
                Volatile.Write(ref initialized, 1);
                return;
            }

            if (configuredPools.Length == 0)
            {
                Volatile.Write(ref initialized, 1);
                return;
            }

            var created = state with
            {
                Pools = configuredPools
                    .Select(definition => new PoolDocument(
                        definition.Name.Value,
                        definition.Capacity,
                        definition.Capacity,
                        definition.ReviewAfter.Ticks,
                        0))
                    .ToArray()
            };
            if (await TryAppendAsync(version, "pools-created", created, cancellationToken)
                    .ConfigureAwait(false))
            {
                Volatile.Write(ref initialized, 1);
                return;
            }
        }

        throw SerializationFailure("startup");
    }

    internal async ValueTask<IReadOnlyList<DurableResourcePoolSnapshot>> ListManagementAsync(
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var (_, state) = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
        return state.Pools
            .OrderBy(pool => pool.Name, StringComparer.Ordinal)
            .Select(pool => ManagementSnapshot(state, pool))
            .ToArray();
    }

    internal async ValueTask<DurableResourcePoolSnapshot> GetManagementAsync(
        ResourcePoolName pool,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pool);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var (_, state) = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
        var found = FindPool(state, pool.Value) ??
            throw ResourcePoolNotConfiguredException.For([pool]);
        return ManagementSnapshot(state, found);
    }

    internal async ValueTask<DurableResourcePoolResizeResult> ResizeManagementAsync(
        ResourcePoolName pool,
        int capacity,
        ResourcePoolOperationId operationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(pool);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentNullException.ThrowIfNull(operationId);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        for (var retry = 0; retry < MaxConflictRetries; retry++)
        {
            var loaded = await LoadStateWithMetadataAsync(cancellationToken).ConfigureAwait(false);
            var version = loaded.Version;
            var state = loaded.State;
            var found = FindPool(state, pool.Value) ??
                throw ResourcePoolNotConfiguredException.For([pool]);
            var recorded = state.ResizeOperations.SingleOrDefault(candidate =>
                string.Equals(candidate.OperationId, operationId.Value, StringComparison.Ordinal));
            if (recorded is not null)
            {
                if (string.Equals(recorded.PoolName, pool.Value, StringComparison.Ordinal) &&
                    recorded.Capacity == capacity)
                {
                    return new DurableResourcePoolResizeResult.Applied(
                        operationId,
                        pool,
                        capacity,
                        ResizeReplaySnapshot(loaded, found, recorded));
                }

                return new DurableResourcePoolResizeResult.Conflict(
                    operationId,
                    ResourcePoolName.Create(recorded.PoolName),
                    recorded.Capacity,
                    pool,
                    capacity);
            }

            var resized = found with { CurrentCapacity = capacity };
            var updated = state with { Pools = Replace(state.Pools, found, resized) };
            Dictionary<InstanceId, long>? checkpoints = null;
            AdmissionRead? admissions = null;
            WaiterDocument[] promoted = [];
            if (capacity > found.CurrentCapacity && state.Waiters.Length != 0)
            {
                admissions = await ReadWaiterAdmissionsAsync(state, cancellationToken).ConfigureAwait(false);
                var promotion = PromoteWaiters(updated, (clock ?? TimeProvider.System).GetUtcNow(), admissions, version + 1);
                if (workflows is null && promotion.Granted.Any(waiter => waiter.ProtectionToken is not null))
                    throw new InvalidOperationException("Resizing a pool with a grantable scoped waiter requires the workflow event store.");
                updated = promotion.State;
                promoted = promotion.Granted;
                checkpoints = admissions.ForPromotions(promoted);
            }

            var snapshot = ManagementSnapshot(updated, resized);
            updated = updated with
            {
                ResizeOperations = [.. updated.ResizeOperations, new ResizeOperationDocument(operationId.Value, pool.Value, capacity, snapshot)]
            };
            if (await TryAppendAsync(version, "pool-resized", updated, cancellationToken, checkpoints)
                    .ConfigureAwait(false))
            {
                QueuePromotions(admissions, promoted);
                return new DurableResourcePoolResizeResult.Applied(
                    operationId,
                    pool,
                    capacity,
                    snapshot);
            }
        }

        throw SerializationFailure("resize");
    }

    public async Task UpsertPoolAsync(
        ResourcePoolDefinition definition,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentException.ThrowIfNullOrWhiteSpace(definition.Name);
        ArgumentOutOfRangeException.ThrowIfNegative(definition.Capacity);
        cancellationToken.ThrowIfCancellationRequested();

        for (var retry = 0; retry < MaxConflictRetries; retry++)
        {
            var (version, state) = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
            var existing = FindPool(state, definition.Name);
            if (existing is not null)
            {
                if (existing.CreationCapacity != definition.Capacity ||
                    existing.ReviewAfterTicks != definition.LeaseDuration?.Ticks)
                {
                    throw new InvalidOperationException(
                        $"Resource pool '{definition.Name}' creation definition does not match persisted governance state.");
                }

                return;
            }

            var added = new PoolDocument(
                definition.Name,
                definition.Capacity,
                definition.Capacity,
                definition.LeaseDuration?.Ticks,
                0);
            var updated = state with { Pools = [.. state.Pools, added] };
            if (await TryAppendAsync(version, "pool-created", updated, cancellationToken)
                    .ConfigureAwait(false))
            {
                return;
            }
        }

        throw SerializationFailure("pool creation");
    }

    public async Task<ResourcePoolAcquireResult> AcquireAsync(ResourcePoolAcquireRequest request, CancellationToken cancellationToken) =>
        (await AcquireCoreAsync(request, cancellationToken).ConfigureAwait(false)).Result;

    Task<DurableResourceLeaseAcquireResult> IDurableResourceLeaseOwnershipStore.AcquireWithProvenanceAsync(
        ResourcePoolAcquireRequest request, CancellationToken cancellationToken) => AcquireCoreAsync(request, cancellationToken);

    private async Task<DurableResourceLeaseAcquireResult> AcquireCoreAsync(
        ResourcePoolAcquireRequest request, CancellationToken cancellationToken)
    {
        request = ValidateAndCopyAcquireRequest(request);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        for (var retry = 0; retry < MaxConflictRetries; retry++)
        {
            var (version, state) = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
            if (request.Requirements.Any(requirement => FindPool(state, requirement.PoolName) is null))
            {
                return new ResourcePoolAcquireResult(
                    ResourcePoolAcquireStatus.Rejected,
                    [],
                    null,
                    "One or more resource pools do not exist.");
            }

            if (request.ProtectionToken is { } token &&
                state.ReleaseEvidence.Any(evidence => evidence.ProtectionToken == token.Value))
                return new ResourcePoolAcquireResult(ResourcePoolAcquireStatus.Rejected, [], null, "Lease occurrence is closed.");

            ScopedRequestRead? canonical = null;
            if (request.ProtectionToken is not null)
            {
                canonical = await CanonicalScopedRequestAsync(request, cancellationToken).ConfigureAwait(false);
                if (canonical is null)
                    return new ResourcePoolAcquireResult(ResourcePoolAcquireStatus.Rejected, [], null, "Scoped request conflicts with its owning occurrence.");
                request = canonical.Request;
            }
            var held = TicketsFor(state, request.HolderInstanceId, request.HolderKey);
            var priorOrigin = request.ProtectionToken is { } originToken
                ? state.ReservationProvenance.SingleOrDefault(p => p.ProtectionToken == originToken.Value) : null;
            if (request.ProtectionToken is not null && (held.Length != 0 || priorOrigin is not null) &&
                (!ExactRequirements(request.Requirements, held) || priorOrigin is not null &&
                    (canonical is null || ProofOwner(priorOrigin) != canonical.Owner || priorOrigin.WorkflowVersion > canonical.Version ||
                     !ExactTickets(priorOrigin.Tickets, held.Select(MaterializeTicket).ToArray()))))
                return new ResourcePoolAcquireResult(ResourcePoolAcquireStatus.Rejected, [], null, "Existing scoped reservation failed exact replay validation.");
            if (Satisfies(held, request.Requirements))
            {
                if (request.ProtectionToken is { } replayToken && (!ExactRequirements(request.Requirements, held) ||
                    held.Any(t => t.ProtectionToken != replayToken.Value || t.FiberOccurrence != request.FiberId?.Value ||
                        t.ScopeOccurrence != request.ScopeId?.Value)))
                    return new ResourcePoolAcquireResult(ResourcePoolAcquireStatus.Rejected, [], null, "Held reservation conflicts with scoped identity.");
                var origin = request.ProtectionToken is { } heldToken
                    ? state.ReservationProvenance.SingleOrDefault(p => p.ProtectionToken == heldToken.Value) : null;
                return new(new ResourcePoolAcquireResult(ResourcePoolAcquireStatus.Granted,
                    held.Select(MaterializeTicket).ToArray(), null, null), origin is null ? null : MaterializeProof(origin));
            }

            var queued = FindWaiter(state, request.HolderInstanceId, request.HolderKey);
            if (queued is not null)
            {
                if (request.ProtectionToken is { } queuedToken && (queued.ProtectionToken != queuedToken.Value ||
                    queued.FiberOccurrence != request.FiberId?.Value || queued.ScopeOccurrence != request.ScopeId?.Value ||
                    !SameRequirements(request.Requirements, queued.Requirements.Select(r => new ResourcePoolRequirement(r.PoolName, r.Units)).ToArray())))
                    return new ResourcePoolAcquireResult(ResourcePoolAcquireStatus.Rejected, [], null, "Queued reservation conflicts with scoped identity.");
                return new ResourcePoolAcquireResult(
                    ResourcePoolAcquireStatus.Queued,
                    [],
                    MaterializeWaiter(queued),
                    null);
            }

            var admissions = await ReadAdmissionsAsync([(request.HolderInstanceId, request.HolderKey, request.ProtectionToken?.Value)],
                cancellationToken).ConfigureAwait(false);
            if (request.ProtectionToken is { } requestedToken && (!admissions.Allows(requestedToken.Value) ||
                !admissions.Owners.TryGetValue(requestedToken.Value, out var selectedOwner) || !RequestMatchesProof(request, selectedOwner)))
                return new ResourcePoolAcquireResult(ResourcePoolAcquireStatus.Rejected, [], null, "Lease occurrence is no longer pending.");

            if (state.Waiters.Length == 0 && CanGrant(state, request.Requirements))
            {
                var (grantedState, tickets) = Grant(state, request, request.RequestedAt, admissions, version + 1);
                if (await TryAppendAsync(version, "reservation-granted", grantedState, cancellationToken, admissions.Versions)
                        .ConfigureAwait(false))
                {
                    var origin = request.ProtectionToken is { } grantedToken
                        ? grantedState.ReservationProvenance.Single(p => p.ProtectionToken == grantedToken.Value) : null;
                    return new(new ResourcePoolAcquireResult(ResourcePoolAcquireStatus.Granted,
                        tickets.Select(MaterializeTicket).ToArray(), null, null), origin is null ? null : MaterializeProof(origin));
                }

                continue;
            }

            var waiter = new WaiterDocument(
                Guid.CreateVersion7().ToString("N"),
                request.HolderInstanceId.ToString(),
                request.HolderKey,
                request.Requirements.Select(requirement =>
                    new RequirementDocument(requirement.PoolName, requirement.Count)).ToArray(),
                request.RequestedAt,
                request.ExpiresAt,
                request.FiberId?.Value,
                request.ScopeId?.Value,
                request.ProtectionToken?.Value);
            var queuedState = state with { Waiters = [.. state.Waiters, waiter] };
            if (await TryAppendAsync(version, "reservation-queued", queuedState, cancellationToken, admissions.Versions)
                    .ConfigureAwait(false))
            {
                return new ResourcePoolAcquireResult(
                    ResourcePoolAcquireStatus.Queued,
                    [],
                    MaterializeWaiter(waiter),
                    null);
            }
        }

        throw SerializationFailure("acquisition");
    }

    public Task<ResourcePoolReleaseResult> ReleaseAsync(ResourcePoolReleaseRequest request, CancellationToken cancellationToken) =>
        ReleaseAsync(request, null, cancellationToken);

    async Task<bool> IScopedReservationCloser.CancelQueuedAsync(
        ResourcePoolReleaseRequest request, LeaseProtectionToken token, CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var instance = request.HolderInstanceId;
        var holder = request.HolderKey;
        for (var retry = 0; retry < MaxConflictRetries; retry++)
        {
            var (version, state) = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
            // A promotion can win while the deadline worker is reading the queue.
            // Never treat its grant as evidence of a never-entered body.
            if (TicketsFor(state, instance, holder).Length != 0) return false;
            var prior = state.ReleaseEvidence.SingleOrDefault(row => row.ProtectionToken == token.Value);
            if (prior is not null)
            {
                if (prior.InstanceId != instance.ToString() || prior.HolderKey != holder)
                    throw new InvalidOperationException("Queue cancellation receipt identifies another occurrence.");
                return prior.ConfirmationId is null && prior.Disposition is null && prior.ReleasedTickets.Length == 0;
            }

            var waiter = FindWaiter(state, instance, holder);
            if (waiter is null || waiter.ProtectionToken != token.Value) return false;
            var admissions = await ReadWaiterAdmissionsAsync(state, cancellationToken, instance).ConfigureAwait(false);
            if (!admissions.Tokens.Contains(token.Value)) return false;
            var (next, _, granted) = ReleaseHolder(state, instance, holder, request.ReleasedAt,
                null, admissions, version + 1, token.Value);
            var checkpoints = admissions.ForPromotions(granted);
            checkpoints[instance] = admissions.Versions[instance];
            var priorWithdrawal = GovernanceFence.Withdrawal.Value;
            try
            {
                GovernanceFence.Withdrawal.Value = instance.Value;
                if (!await TryAppendAsync(version, "holder-released", next, cancellationToken, checkpoints)
                        .ConfigureAwait(false)) continue;
            }
            finally { GovernanceFence.Withdrawal.Value = priorWithdrawal; }
            QueuePromotions(admissions, granted);
            return true;
        }
        throw SerializationFailure("queue cancellation");
    }

    Task IScopedReservationCloser.CloseAsync(ResourcePoolReleaseRequest request, LeaseProtectionToken token,
        CancellationToken cancellationToken) => ReleaseAsync(request, token.Value, cancellationToken);

    private async Task<ResourcePoolReleaseResult> ReleaseAsync(
        ResourcePoolReleaseRequest request, string? closingToken, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.HolderKey);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        for (var retry = 0; retry < MaxConflictRetries; retry++)
        {
            var (version, state) = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
            ReleaseEvidenceDocument? prior = null;
            if (closingToken is not null)
            {
                prior = state.ReleaseEvidence.SingleOrDefault(evidence => evidence.ProtectionToken == closingToken);
                if (prior is not null)
                {
                    if (prior.InstanceId != request.HolderInstanceId.ToString() || prior.HolderKey != request.HolderKey)
                        throw new InvalidOperationException("Lease closure conflicts with retained occurrence identity.");
                    // Older writers could admit the same token again after release.
                    // A committed closure also drains any remaining reservation of that occurrence.
                    if (FindWaiter(state, request.HolderInstanceId, request.HolderKey) is null &&
                        TicketsFor(state, request.HolderInstanceId, request.HolderKey).Length == 0)
                        return new ResourcePoolReleaseResult([], []);
                }

                var waiter = FindWaiter(state, request.HolderInstanceId, request.HolderKey);
                if ((waiter is not null && waiter.ProtectionToken != closingToken) ||
                    TicketsFor(state, request.HolderInstanceId, request.HolderKey).Any(t => t.ProtectionToken != closingToken))
                    throw new InvalidOperationException("Lease closure conflicts with current reservation identity.");
            }

            // An executing workflow can settle only its committed intent. The
            // lower-level provider grant alone cannot authorize publication.
            if (closingToken is null && GovernanceFence.CurrentRevision.Value is not null &&
                TicketsFor(state, request.HolderInstanceId, request.HolderKey)
                    .Any(t => t.ProtectionToken is not null))
                throw new InvalidOperationException("Protected release requires a committed settlement intent.");

            // A holder key is observable in pool diagnostics. It is not an
            // execution grant. The append fence validates the captured grant
            // again under the provider lock, including after a takeover.
            if (GovernanceFence.Owner.Value?.Instance != request.HolderInstanceId.Value &&
                (closingToken is not null ||
                 FindWaiter(state, request.HolderInstanceId, request.HolderKey)?.ProtectionToken is not null ||
                 TicketsFor(state, request.HolderInstanceId, request.HolderKey).Any(t => t.ProtectionToken is not null)))
                throw new InvalidOperationException("A scoped release requires the workflow execution grant.");

            var admissions = await ReadWaiterAdmissionsAsync(state, cancellationToken).ConfigureAwait(false);
            var (working, released, granted) = ReleaseHolder(
                state,
                request.HolderInstanceId,
                request.HolderKey,
                request.ReleasedAt,
                confirmationId: null, admissions, version + 1, closingToken);

            // Keep an earlier confirmation and its exact receipt if repairing an old duplicate.
            if (prior is not null) working = working with { ReleaseEvidence = state.ReleaseEvidence };

            var changed = closingToken is not null || released.Length != 0 ||
                state.Waiters.Length != working.Waiters.Length ||
                granted.Length != 0;
            if (!changed)
            {
                return new ResourcePoolReleaseResult([], []);
            }

            if (await TryAppendAsync(version, "holder-released", working, cancellationToken, admissions.ForPromotions(granted))
                    .ConfigureAwait(false))
            {
                QueuePromotions(admissions, granted);
                return new ResourcePoolReleaseResult(
                    released.Select(MaterializeTicket).ToArray(),
                    granted.Select(MaterializeWaiter).ToArray());
            }
        }

        throw SerializationFailure("release");
    }

    public async Task<Option<ResourcePoolReleaseEvidence>> GetReleaseEvidenceAsync(
        LeaseProtectionToken protectionToken,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(protectionToken);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var (_, state) = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
        var evidence = state.ReleaseEvidence.LastOrDefault(candidate =>
            string.Equals(candidate.ProtectionToken, protectionToken.Value, StringComparison.Ordinal));
        return evidence is null || evidence.ConfirmationId is not null &&
            !await IsRecordedConfirmationAsync(state, evidence, cancellationToken).ConfigureAwait(false)
            ? Option<ResourcePoolReleaseEvidence>.None
            : Option<ResourcePoolReleaseEvidence>.Some(MaterializeEvidence(evidence));
    }

    public async Task<Option<LeaseProtectionToken>> GetConfirmationBindingAsync(
        StopConfirmationId confirmationId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(confirmationId);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var (_, state) = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
        var binding = state.ConfirmationBindings.SingleOrDefault(candidate =>
            string.Equals(
                candidate.ConfirmationId,
                confirmationId.Value,
                StringComparison.Ordinal));
        return binding is null
            ? Option<LeaseProtectionToken>.None
            : Option<LeaseProtectionToken>.Some(
                LeaseProtectionToken.Parse(binding.ProtectionToken));
    }

    public async Task<ResourcePoolStopConfirmationStatus> ConfirmAndReleaseAsync(
        ResourcePoolStopConfirmationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.HolderInstanceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.HolderKey);
        ArgumentNullException.ThrowIfNull(request.ProtectionToken);
        ArgumentNullException.ThrowIfNull(request.ConfirmationId);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);

        for (var retry = 0; retry < MaxConflictRetries; retry++)
        {
            var (version, state) = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
            var boundById = state.ConfirmationBindings.SingleOrDefault(candidate =>
                string.Equals(
                    candidate.ConfirmationId,
                    request.ConfirmationId.Value,
                    StringComparison.Ordinal));
            if (boundById is not null && boundById.ProtectionToken != request.ProtectionToken.Value)
                return ResourcePoolStopConfirmationStatus.ConfirmationConflict;

            var prior = state.ReleaseEvidence.LastOrDefault(candidate =>
                string.Equals(
                    candidate.ProtectionToken,
                    request.ProtectionToken.Value,
                    StringComparison.Ordinal));
            if (prior?.ConfirmationId is not null && prior.HolderKey == request.HolderKey &&
                prior.InstanceId == request.HolderInstanceId.ToString() &&
                await IsRecordedConfirmationAsync(state, prior, cancellationToken).ConfigureAwait(false))
                return ResourcePoolStopConfirmationStatus.AlreadyConfirmed;

            if (boundById is not null || prior is not null)
            {
                return ResourcePoolStopConfirmationStatus.TokenNotFound;
            }

            var detached = await ReadDetachedAsync(state, request, cancellationToken).ConfigureAwait(false);
            if (detached is null) return ResourcePoolStopConfirmationStatus.TokenNotFound;
            var held = TicketsFor(state, request.HolderInstanceId, request.HolderKey);
            if (held.Length == 0 ||
                held.Any(ticket => !string.Equals(
                    ticket.ProtectionToken,
                    request.ProtectionToken.Value,
                    StringComparison.Ordinal)))
            {
                return ResourcePoolStopConfirmationStatus.TokenNotFound;
            }

            var admissions = await ReadCloseAdmissionsAsync(state, held, cancellationToken).ConfigureAwait(false);
            var (releasedState, released, granted) = ReleaseHolder(
                state,
                request.HolderInstanceId,
                request.HolderKey,
                request.ConfirmedAt,
                request.ConfirmationId.Value, admissions, version + 1, disposition: detached.Value.Receipt);
            releasedState = releasedState with
            {
                ConfirmationBindings =
                [
                    .. releasedState.ConfirmationBindings,
                    new ConfirmationBindingDocument(
                        request.ConfirmationId.Value,
                        request.ProtectionToken.Value)
                ]
            };
            if (released.Length != 0 &&
                await AppendDispositionAsync(version, "confirmed-holder-released", releasedState,
                    admissions.ForPromotions(granted), detached.Value.Receipt, detached.Value.Position, null, cancellationToken)
                    .ConfigureAwait(false))
            {
                QueuePromotions(admissions, granted);
                return ResourcePoolStopConfirmationStatus.Released;
            }
        }

        throw SerializationFailure("stop confirmation");
    }

    public async Task PurgeReleaseEvidenceAsync(
        InstanceId instanceId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(instanceId);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        for (var retry = 0; retry < MaxConflictRetries; retry++)
        {
            var (version, state) = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
            var instance = instanceId.ToString();
            if (state.Tickets.Any(ticket =>
                    string.Equals(ticket.InstanceId, instance, StringComparison.OrdinalIgnoreCase)) ||
                state.Waiters.Any(waiter =>
                    string.Equals(waiter.InstanceId, instance, StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidOperationException(
                    "Active resource ownership cannot be purged.");
            }

            var removedTokens = state.ReleaseEvidence
                .Where(candidate => string.Equals(
                    candidate.InstanceId,
                    instance,
                    StringComparison.OrdinalIgnoreCase))
                .Select(candidate => candidate.ProtectionToken)
                .Where(value => value is not null)
                .ToHashSet(StringComparer.Ordinal);
            if (removedTokens.Count == 0 &&
                state.ReleaseEvidence.All(candidate => !string.Equals(
                    candidate.InstanceId, instance, StringComparison.OrdinalIgnoreCase)) &&
                state.ReservationProvenance.All(p => p.InstanceId != instance) &&
                state.OwnershipConfirmations.All(p => p.InstanceId != instance))
            {
                return;
            }

            // A released ticket can precede the matching workflow commit.
            // Retirement is irreversible, so a successful check stays valid
            // through the governance compare-and-append and its retries.
            if ((removedTokens.Count != 0 ||
                 state.ReservationProvenance.Any(p => p.InstanceId == instance) ||
                 state.OwnershipConfirmations.Any(p => p.InstanceId == instance)) &&
                ((authorityPort ?? workflows as IInstanceAuthorityStore) is not { } authority ||
                 !await authority.UpdateAuthorityAsync(instanceId.Value,
                     (row, _) => row.Purged && row.Partition == options.PartitionId.Value,
                     cancellationToken).ConfigureAwait(false)))
                throw new InvalidOperationException("Scoped release evidence must survive until workflow retirement.");

            var updated = state with
            {
                ReleaseEvidence = state.ReleaseEvidence
                    .Where(candidate => !string.Equals(
                        candidate.InstanceId,
                        instance,
                        StringComparison.OrdinalIgnoreCase))
                    .ToArray(),
                ConfirmationBindings = state.ConfirmationBindings
                    .Where(binding => !removedTokens.Contains(binding.ProtectionToken))
                    .ToArray(),
                ReservationProvenance = state.ReservationProvenance.Where(p => p.InstanceId != instance).ToArray(),
                OwnershipConfirmations = state.OwnershipConfirmations.Where(p => p.InstanceId != instance).ToArray()
            };
            if (await TryAppendAsync(
                    version,
                    "release-evidence-purged",
                    updated,
                    cancellationToken).ConfigureAwait(false))
            {
                return;
            }
        }

        throw SerializationFailure("release-evidence purge");
    }

    public async Task<Option<ResourcePoolSnapshot>> GetPoolAsync(
        string poolName,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(poolName);
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var (_, state) = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
        var pool = FindPool(state, poolName);
        return pool is null
            ? Option<ResourcePoolSnapshot>.None
            : Option<ResourcePoolSnapshot>.Some(ProviderSnapshot(state, pool));
    }

    public async Task<IReadOnlyList<ResourcePoolSnapshot>> ListPoolsAsync(
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        var (_, state) = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
        return state.Pools
            .OrderBy(pool => pool.Name, StringComparer.Ordinal)
            .Select(pool => ProviderSnapshot(state, pool))
            .ToArray();
    }

    public async Task<ResourcePoolExpiryResult> ExpireTicketsAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        await EnsureInitializedAsync(cancellationToken).ConfigureAwait(false);
        for (var retry = 0; retry < MaxConflictRetries; retry++)
        {
            var (version, state) = await LoadStateAsync(cancellationToken).ConfigureAwait(false);
            var newlyExpired = state.Tickets
                .Where(ticket =>
                    ticket.ReviewDeadline is { } deadline &&
                    deadline <= now &&
                    !ticket.ReviewMarked)
                .ToArray();
            if (newlyExpired.Length == 0)
            {
                return new ResourcePoolExpiryResult([]);
            }

            var ids = newlyExpired.Select(ticket => ticket.TicketId).ToHashSet(StringComparer.Ordinal);
            var updated = state with
            {
                Tickets = state.Tickets
                    .Select(ticket => ids.Contains(ticket.TicketId)
                        ? ticket with { ReviewMarked = true }
                        : ticket)
                    .ToArray(),
                ExpiredTickets =
                [
                    .. state.ExpiredTickets,
                    .. newlyExpired.Select(ticket => new ExpiredTicketDocument(ticket.TicketId, now))
                ]
            };
            if (await TryAppendAsync(version, "tickets-review-marked", updated, cancellationToken)
                    .ConfigureAwait(false))
            {
                return new ResourcePoolExpiryResult(
                    newlyExpired
                        .Select(ticket => new ResourcePoolExpiredTicket(
                            MaterializeTicket(ticket with { ReviewMarked = true }),
                            now))
                        .ToArray());
            }
        }

        throw SerializationFailure("ticket review");
    }

    private async ValueTask EnsureInitializedAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref initialized) == 0)
        {
            await InitializeAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private sealed record AdmissionRead(HashSet<string> Tokens, Dictionary<InstanceId, long> Versions, bool CheckOwner)
    {
        internal Dictionary<string, LeaseProofDocument> Owners { get; } = new(StringComparer.Ordinal);

        internal Dictionary<InstanceId, long> ForPromotions(WaiterDocument[] granted) =>
            granted.Where(w => w.ProtectionToken is not null).Select(w => InstanceId.Parse(w.InstanceId))
                .Distinct().Where(Versions.ContainsKey).ToDictionary(id => id, id => Versions[id]);

        internal bool Allows(string token) => !CheckOwner || Tokens.Contains(token);
    }

    private void QueuePromotions(AdmissionRead? admissions, WaiterDocument[] granted)
    {
        if (promotionQueue is null || admissions is null) return;
        foreach (var waiter in granted)
        {
            if (waiter.ProtectionToken is { } token && admissions.Owners.TryGetValue(token, out var proof))
                promotionQueue.Enqueue(ProofOwner(proof));
        }
    }

    private Task<AdmissionRead> ReadWaiterAdmissionsAsync(GovernanceDocument state, CancellationToken cancellationToken,
        InstanceId? withdrawal = null) =>
        ReadAdmissionsAsync(state.Waiters.Where(w => w.ProtectionToken is not null)
            .Select(w => (InstanceId.Parse(w.InstanceId), w.HolderKey, w.ProtectionToken)), cancellationToken, withdrawal);

    private async Task<AdmissionRead> ReadAdmissionsAsync(IEnumerable<(InstanceId Instance, string Holder, string? Token)> candidates,
        CancellationToken cancellationToken, InstanceId? withdrawal = null)
    {
        var result = new AdmissionRead([], [], workflows is not null);
        if (workflows is null) return result;
        foreach (var group in candidates.Where(c => c.Token is not null).GroupBy(c => c.Instance))
        {
            var origin = Guid.Empty;
            if ((authorityPort ?? workflows as IInstanceAuthorityStore) is { } authority)
            {
                var admission = await authority.UpdateAuthorityAsync(group.Key.Value,
                    (row, now) => (row.Store, Allowed: group.Key.Equals(withdrawal) ||
                        row.CanReserve(options.PartitionId.Value, now)), cancellationToken).ConfigureAwait(false);
                if (!admission.Allowed) continue;
                origin = admission.Store;
            }
            var current = await workflows.LoadCheckpointAsync(group.Key, cancellationToken).ConfigureAwait(false);
            if (!current.HasValue || current.Value.ContentType != DurableExecutionEnvelopeV2.ContentType ||
                (DurableScopedReservationRecovery.IsTerminal(current.Value) || current.Value.Status == WorkflowInstanceStatus.CancellationRequested)) continue;
            var envelope = DurableExecutionEnvelopeV2.Deserialize(current.Value.Payload);
            if (!envelope.InstanceId.Equals(group.Key)) continue;
            foreach (var candidate in group)
            {
                var obligation = envelope.OwnedObligations.SingleOrDefault(o => o.ProtectionToken == candidate.Token && o.HolderKey == candidate.Holder &&
                        o.Kind == DurableOwnedObligationKind.Resource && o.LeasePhase is ("Queued" or "PendingCommit") &&
                        envelope.Fibers.Any(f => f.FiberId == o.FiberId && f.OwningScopeId == o.ScopeId &&
                            f.Phase is not (DurableFiberPhase.Completed or DurableFiberPhase.Failed or DurableFiberPhase.Cancelled)));
                if (obligation is null) continue;
                result.Tokens.Add(candidate.Token!);
                result.Versions[group.Key] = current.Value.StreamVersion.Value;
                result.Owners.Add(candidate.Token!, NewProof(Owner(envelope, obligation), current.Value.StreamVersion.Value,
                    0, obligation.LeaseRequirements, []) with { Store = origin });
            }
        }
        return result;
    }

    private async ValueTask<bool> TryAppendAsync(
        long expectedVersion,
        string operation,
        GovernanceDocument state,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<InstanceId, long>? checkpoints = null)
    {
        var record = CreateRecord(
            expectedVersion + 1,
            new GovernanceEnvelope(StateCommitted, operation, state));
        if (checkpoints is { Count: > 0 })
        {
            if (store is not ICheckpointGuardedResourceGovernanceStore guarded)
                throw new NotSupportedException("Scoped resource admission requires checkpoint-guarded governance writes.");
            var result = await guarded.AppendIfCurrentAsync(options.PartitionId, expectedVersion, [record], checkpoints,
                cancellationToken).ConfigureAwait(false);
            var committed = ValidateAppendResult(result, expectedVersion);
            if (committed) await ReportPromotionsAsync(operation, state, expectedVersion + 1, cancellationToken).ConfigureAwait(false);
            return committed;
        }
        var append = await store.AppendAsync(
            options.PartitionId,
            expectedVersion,
            [record],
            cancellationToken).ConfigureAwait(false);
        var appended = ValidateAppendResult(append, expectedVersion);
        if (appended) await ReportPromotionsAsync(operation, state, expectedVersion + 1, cancellationToken).ConfigureAwait(false);
        return appended;
    }

    private static bool ValidateAppendResult(ResourceGovernanceAppendResult result, long expectedVersion)
    {
        if (result is not ResourceGovernanceAppendResult.Committed committed) return false;
        if (committed.Version != expectedVersion + 1)
            throw new InvalidOperationException("Governance append returned a commit position different from its immutable batch.");
        return true;
    }

    private void ValidateCreationAgreement(GovernanceDocument state)
    {
        if (state.Pools.Length != configuredPools.Length)
        {
            throw new InvalidOperationException(
                "Configured durable resource pools do not match persisted creation definitions.");
        }

        foreach (var configured in configuredPools)
        {
            var persisted = FindPool(state, configured.Name.Value);
            if (persisted is null ||
                configured.Capacity != persisted.CreationCapacity ||
                configured.ReviewAfter.Ticks != persisted.ReviewAfterTicks)
            {
                throw new InvalidOperationException(
                    $"Durable resource pool '{configured.Name}' does not match its persisted creation definition.");
            }
        }
    }

    private async ValueTask<(long Version, GovernanceDocument State)> LoadStateAsync(CancellationToken cancellationToken)
    {
        var loaded = await LoadStateWithMetadataAsync(cancellationToken).ConfigureAwait(false);
        return (loaded.Version, loaded.State);
    }

    private async ValueTask<LoadedGovernanceState> LoadStateWithMetadataAsync(CancellationToken cancellationToken)
    {
        var head = await store.LoadLatestAsync(options.PartitionId, cancellationToken).ConfigureAwait(false);
        if (!options.PartitionId.Equals(head.PartitionId))
        {
            throw new InvalidOperationException($"Governance store returned partition '{head.PartitionId}' for '{options.PartitionId}'.");
        }

        if (head.Record is null) return new(0, GovernanceDocument.Empty, null, ReadOnlyMemory<byte>.Empty);

        lock (decodeGate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (decodedState.Version == head.Version && decodedChecksum == head.Record.Checksum)
                return decodedState;

            // Do not use speculative poststates. Only fully validated reads may
            // populate the cache, including the exact bytes used by legacy replay.
            decodedState = DecodeState(head.Record);
            decodedChecksum = head.Record.Checksum;
            return decodedState;
        }
    }

    // The append-only portion of a canonical v1 release array dominates large
    // snapshots. Cache its exact JSON (without the brackets) and private objects.
    // Replacements, purges, legacy spellings and different layouts use full JSON.
    private sealed record History(ReleaseEvidenceDocument[] Entries, ReadOnlyMemory<byte> Bytes);
    private History? history;
    private static ReadOnlySpan<byte> HistoryStart => ",\"ReleaseEvidence\":["u8;
    private static ReadOnlySpan<byte> HistoryEnd => "],\"ConfirmationBindings\":["u8;

    private static GovernanceEnvelope ParseEnvelope(ReadOnlySpan<byte> payload) =>
        JsonSerializer.Deserialize<GovernanceEnvelope>(payload, RecoveryJson)
            ?? throw new JsonException("Empty governance envelope.");

    private static GovernanceEnvelope? ReadWithHistory(ReadOnlyMemory<byte> payload, History prior, out History? next)
    {
        next = null;
        var bytes = payload.Span;
        var marker = bytes.IndexOf(HistoryStart);
        if (marker < 0) return null;
        var offset = marker + HistoryStart.Length;
        if (!bytes[offset..].StartsWith(prior.Bytes.Span)) return null;
        var end = offset + prior.Bytes.Length;
        if (end == bytes.Length || bytes[end] is not ((byte)',' or (byte)']')) return null;
        var appended = bytes[end] == (byte)',';
        var suffix = bytes[(appended ? end + 1 : end)..];
        var shortened = new byte[offset + suffix.Length];
        bytes[..offset].CopyTo(shortened);
        suffix.CopyTo(shortened.AsSpan(offset));

        // Accept the shortcut only for the precise shape emitted by our writer.
        // This also excludes duplicate/unknown properties, nested lookalikes
        // and trailing commas. Always validate the reconstructed document below.
        GovernanceEnvelope envelope;
        try { envelope = ParseEnvelope(shortened); }
        catch (JsonException) { return null; }
        var tail = envelope.State.ReleaseEvidence;
        if (appended != (tail.Length > 0) ||
            !shortened.AsSpan().SequenceEqual(WriteEnvelope(envelope))) return null;
        var close = suffix.IndexOf(HistoryEnd);
        if (close < 0) return null;
        ReleaseEvidenceDocument[] entries = appended ? [.. prior.Entries, .. tail] : prior.Entries;
        next = new(entries, payload.Slice(offset, bytes.Length - suffix.Length + close - offset));
        return envelope with { State = envelope.State with { ReleaseEvidence = entries } };
    }

    private static byte[] WriteEnvelope(GovernanceEnvelope value) =>
        JsonSerializer.SerializeToUtf8Bytes(value);

    private byte[] SerializeEnvelope(GovernanceEnvelope value)
    {
        History? prior;
        lock (decodeGate) prior = history;
        var entries = value.State.ReleaseEvidence;
        if (prior is null || entries.Length < prior.Entries.Length)
            return WriteEnvelope(value);
        for (var i = 0; i < prior.Entries.Length; i++)
            if (!ReferenceEquals(prior.Entries[i], entries[i]))
                return WriteEnvelope(value);

        var tail = entries[prior.Entries.Length..];
        var shortened = WriteEnvelope(value with
        {
            State = value.State with { ReleaseEvidence = tail }
        });
        var marker = shortened.AsSpan().IndexOf(HistoryStart);
        if (marker < 0) return WriteEnvelope(value);
        var offset = marker + HistoryStart.Length;
        var result = new byte[checked(shortened.Length + prior.Bytes.Length + (tail.Length == 0 ? 0 : 1))];
        shortened.AsSpan(0, offset).CopyTo(result);
        prior.Bytes.Span.CopyTo(result.AsSpan(offset));
        var end = offset + prior.Bytes.Length;
        if (tail.Length != 0) result[end++] = (byte)',';
        shortened.AsSpan(offset).CopyTo(result.AsSpan(end));
        return result;
    }

    private LoadedGovernanceState DecodeState(ResourceGovernanceRecord record)
    {
        var payload = record.Payload;
        History? next = null;
        GovernanceEnvelope envelope;
        try
        {
            envelope = (history is null ? null : ReadWithHistory(payload, history, out next))
                ?? ParseEnvelope(payload.Span);
        }
        catch (JsonException error)
        {
            throw new InvalidOperationException(
                $"Unreadable resource governance record for partition '{options.PartitionId}' at version {record.Sequence}.", error);
        }

        if (!string.Equals(envelope.Kind, StateCommitted, StringComparison.Ordinal))
            throw new InvalidOperationException($"Unknown durable resource-governance record '{envelope.Kind}'.");

        var validated = ValidateDocument(envelope.State);
        ValidateProofPositions(validated, record.Sequence);
        if (next is null && validated.ReleaseEvidence.Length >= 64)
        {
            // Derive the prefix only from our canonical writer. A legacy envelope
            // may have different member order, escaping or optional fields.
            var canonical = WriteEnvelope(envelope);
            var marker = canonical.AsSpan().IndexOf(HistoryStart);
            if (marker >= 0)
            {
                var offset = marker + HistoryStart.Length;
                var length = canonical.AsSpan(offset).IndexOf(HistoryEnd);
                if (length > 0) next = new(validated.ReleaseEvidence, canonical.AsMemory(offset, length));
            }
        }
        history = next;
        return new(record.Sequence, validated, envelope.Operation, payload);
    }

    private static DurableResourcePoolSnapshot ResizeReplaySnapshot(
        LoadedGovernanceState loaded, PoolDocument pool, ResizeOperationDocument recorded)
    {
        if (recorded.Snapshot is { } snapshot) return snapshot;

        // Only an intact old writer's own latest poststate proves its returned response.
        var last = loaded.State.ResizeOperations[^1];
        if (loaded.Operation == "pool-resized" && last.OperationId == recorded.OperationId &&
            last.PoolName == recorded.PoolName && last.Capacity == recorded.Capacity &&
            pool.CurrentCapacity == recorded.Capacity)
        {
            using var raw = JsonDocument.Parse(loaded.Payload);
            var operation = raw.RootElement.GetProperty("State").GetProperty("ResizeOperations").EnumerateArray().Last();
            if (!operation.TryGetProperty("Snapshot", out _))
            {
                var tickets = loaded.State.Tickets.Where(ticket => ticket.PoolName == pool.Name).ToArray();
                var reserved = tickets.Sum(ticket => ticket.Units);
                // Preserve the inspected historical writer's marked-only deadline arithmetic.
                return new(ResourcePoolName.Create(pool.Name), pool.CurrentCapacity, reserved,
                    Math.Max(0, reserved - pool.CurrentCapacity),
                    loaded.State.Waiters.Count(waiter => waiter.Requirements.Any(requirement => requirement.PoolName == pool.Name)),
                    tickets.Where(ticket => ticket.ReviewMarked).Select(ticket => ticket.ReviewDeadline)
                        .Where(deadline => deadline is not null).Min());
            }
        }

        throw new InvalidOperationException(
            $"The original response for legacy resource pool resize operation '{recorded.OperationId}' is unavailable in the latest committed state.");
    }

    private static GovernanceDocument ValidateDocument(GovernanceDocument candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        candidate = candidate with { ReservationProvenance = candidate.ReservationProvenance ?? [],
            OwnershipConfirmations = candidate.OwnershipConfirmations ?? [] };
        ValidateOwnershipProofs(candidate);
        if (candidate.Pools.Length == 0 ||
            candidate.Pools.Contains(null) || candidate.Tickets.Contains(null) || candidate.Waiters.Contains(null) ||
            candidate.ExpiredTickets.Contains(null) || candidate.ResizeOperations.Contains(null) ||
            candidate.ReleaseEvidence.Contains(null) || candidate.ConfirmationBindings.Contains(null))
        {
            throw new InvalidOperationException("A committed governance state contains no pools or has a null entry.");
        }

        var pools = new Dictionary<string, PoolDocument>(StringComparer.Ordinal);
        foreach (var pool in candidate.Pools)
        {
            if (string.IsNullOrWhiteSpace(pool.Name) || pool.CreationCapacity < 0 ||
                pool.CurrentCapacity < 1 || pool.NextProviderGeneration < 0 || !pools.TryAdd(pool.Name, pool))
            {
                throw new InvalidOperationException("A governance state contains an invalid or duplicate pool.");
            }
        }

        if (candidate.Tickets.Select(ticket => ticket.TicketId).Distinct(StringComparer.Ordinal).Count() !=
            candidate.Tickets.Length ||
            candidate.Waiters.Select(waiter => waiter.WaiterId).Distinct(StringComparer.Ordinal).Count() !=
            candidate.Waiters.Length ||
            candidate.ResizeOperations.Select(operation => operation.OperationId)
                .Distinct(StringComparer.Ordinal).Count() != candidate.ResizeOperations.Length ||
            candidate.ConfirmationBindings.Select(binding => binding.ConfirmationId)
                .Distinct(StringComparer.Ordinal).Count() != candidate.ConfirmationBindings.Length)
        {
            throw new InvalidOperationException("A governance state contains duplicate durable identities.");
        }

        static bool ValidGuid(string value, string format) =>
            Guid.TryParseExact(value, format, out var id) && id != Guid.Empty;

        bool InvalidTicket(TicketDocument ticket) =>
            !ValidGuid(ticket.TicketId, "N") || !ValidGuid(ticket.InstanceId, "D") ||
            string.IsNullOrWhiteSpace(ticket.HolderKey) || ticket.Units <= 0 || ticket.ProviderGeneration <= 0 ||
            !pools.TryGetValue(ticket.PoolName, out var pool) || ticket.ProviderGeneration > pool.NextProviderGeneration;

        if (candidate.Tickets.Any(InvalidTicket) ||
            candidate.Waiters.Any(waiter =>
                !ValidGuid(waiter.WaiterId, "N") ||
                !ValidGuid(waiter.InstanceId, "D") || string.IsNullOrWhiteSpace(waiter.HolderKey) ||
                waiter.Requirements.Length == 0 ||
                waiter.Requirements.Any(requirement =>
                    requirement is null || requirement.Units <= 0 ||
                    !pools.ContainsKey(requirement.PoolName)) ||
                (waiter.Requirements.Length > 1 && waiter.Requirements
                    .Select(requirement => requirement.PoolName)
                    .Distinct(StringComparer.Ordinal).Count() != waiter.Requirements.Length)) ||
            candidate.ExpiredTickets.Any(ticket => !ValidGuid(ticket.TicketId, "N")) ||
            candidate.ResizeOperations.Any(operation =>
                string.IsNullOrWhiteSpace(operation.OperationId) || operation.Capacity < 1 ||
                !pools.ContainsKey(operation.PoolName) ||
                operation.Snapshot is { } receipt &&
                    (receipt.Name.Value != operation.PoolName || receipt.ConfiguredCapacity != operation.Capacity ||
                     receipt.ReservedUnits < 0 || receipt.QueuedRequestCount < 0 ||
                     receipt.ResizeDebt != Math.Max(0, receipt.ReservedUnits - operation.Capacity))) ||
            candidate.ReleaseEvidence.Any(evidence =>
                !ValidGuid(evidence.InstanceId, "D") ||
                string.IsNullOrWhiteSpace(evidence.HolderKey) ||
                (evidence.ProtectionToken is { } evidenceToken && !LeaseProtectionToken.TryParse(evidenceToken, out _)) ||
                (evidence.ReleasedTickets.Length == 0 &&
                 (evidence.ProtectionToken is null || evidence.ConfirmationId is not null)) ||
                evidence.ReleasedTickets.Any(ticket => ticket is null || InvalidTicket(ticket) ||
                    !string.Equals(ticket.InstanceId, evidence.InstanceId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(ticket.HolderKey, evidence.HolderKey, StringComparison.Ordinal) ||
                    !string.Equals(ticket.ProtectionToken, evidence.ProtectionToken, StringComparison.Ordinal))) ||
            candidate.ConfirmationBindings.Any(binding =>
                string.IsNullOrWhiteSpace(binding.ConfirmationId) ||
                string.IsNullOrWhiteSpace(binding.ProtectionToken)))
        {
            throw new InvalidOperationException("A governance state contains malformed resource accounting.");
        }

        return candidate;
    }

    private ResourceGovernanceRecord CreateRecord(long sequence, GovernanceEnvelope value)
    {
        var payload = SerializeEnvelope(value);
        var checksum = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        return ResourceGovernanceRecord.FromPersisted(
            sequence,
            ResourceGovernanceRecord.V1Format,
            payload,
            checksum);
    }

    private static (GovernanceDocument State, TicketDocument[] Tickets) Grant(
        GovernanceDocument state,
        ResourcePoolAcquireRequest request,
        DateTimeOffset acquiredAt, AdmissionRead admissions, long governanceVersion)
    {
        var pools = state.Pools.ToArray();
        var granted = new List<TicketDocument>();
        foreach (var requirement in request.Requirements.OrderBy(
                     requirement => requirement.PoolName,
                     StringComparer.Ordinal))
        {
            var poolIndex = Array.FindIndex(
                pools,
                pool => string.Equals(pool.Name, requirement.PoolName, StringComparison.Ordinal));
            var pool = pools[poolIndex];
            var generation = pool.NextProviderGeneration + 1;
            pools[poolIndex] = pool with { NextProviderGeneration = generation };
            granted.Add(new TicketDocument(
                Guid.CreateVersion7().ToString("N"),
                requirement.PoolName,
                requirement.Count,
                request.HolderInstanceId.ToString(),
                request.HolderKey,
                acquiredAt,
                request.ExpiresAt,
                request.FiberId?.Value,
                request.ScopeId?.Value,
                generation,
                pool.ReviewAfterTicks is { } ticks ? acquiredAt + TimeSpan.FromTicks(ticks) : null,
                false,
                request.ProtectionToken?.Value));
        }

        return (
            state with
            {
                Pools = pools,
                Tickets = [.. state.Tickets, .. granted],
                ReservationProvenance = request.ProtectionToken is { } token && admissions.Owners.TryGetValue(token.Value, out var owner)
                    ? [.. state.ReservationProvenance, owner with { GovernanceVersion = governanceVersion, Tickets = granted.ToArray() }]
                    : state.ReservationProvenance
            },
            granted.ToArray());
    }

    private static bool CanGrant(
        GovernanceDocument state,
        IEnumerable<ResourcePoolRequirement> requirements)
    {
        foreach (var requirement in requirements)
        {
            var pool = FindPool(state, requirement.PoolName);
            if (pool is null)
            {
                return false;
            }

            var reserved = state.Tickets
                .Where(ticket => string.Equals(ticket.PoolName, requirement.PoolName, StringComparison.Ordinal))
                .Sum(ticket => ticket.Units);
            if (pool.CurrentCapacity - reserved < requirement.Count)
            {
                return false;
            }
        }

        return true;
    }

    private static bool Satisfies(
        IReadOnlyList<TicketDocument> held,
        IReadOnlyList<ResourcePoolRequirement> requirements) =>
        held.Count != 0 && requirements.All(requirement =>
            held.Where(ticket => string.Equals(
                    ticket.PoolName,
                    requirement.PoolName,
                    StringComparison.Ordinal))
                .Sum(ticket => ticket.Units) >= requirement.Count);

    private static TicketDocument[] TicketsFor(
        GovernanceDocument state,
        InstanceId instanceId,
        string holderKey) =>
        state.Tickets.Where(ticket => HolderMatches(ticket, instanceId, holderKey)).ToArray();

    private static WaiterDocument? FindWaiter(
        GovernanceDocument state,
        InstanceId instanceId,
        string holderKey) =>
        state.Waiters.SingleOrDefault(waiter => HolderMatches(waiter, instanceId, holderKey));

    private static bool HolderMatches(
        TicketDocument ticket,
        InstanceId instanceId,
        string holderKey) =>
        string.Equals(ticket.InstanceId, instanceId.ToString(), StringComparison.OrdinalIgnoreCase) &&
        string.Equals(ticket.HolderKey, holderKey, StringComparison.Ordinal);

    private static bool HolderMatches(
        WaiterDocument waiter,
        InstanceId instanceId,
        string holderKey) =>
        string.Equals(waiter.InstanceId, instanceId.ToString(), StringComparison.OrdinalIgnoreCase) &&
        string.Equals(waiter.HolderKey, holderKey, StringComparison.Ordinal);

    private static PoolDocument? FindPool(GovernanceDocument state, string name) =>
        state.Pools.SingleOrDefault(pool => string.Equals(pool.Name, name, StringComparison.Ordinal));

    private static T[] Replace<T>(T[] values, T current, T replacement)
        where T : notnull
    {
        var copy = values.ToArray();
        var index = Array.IndexOf(copy, current);
        if (index < 0)
        {
            throw new InvalidOperationException("A governance state member could not be replaced.");
        }

        copy[index] = replacement;
        return copy;
    }

    private static ResourcePoolTicket MaterializeTicket(TicketDocument ticket) =>
        new(
            Guid.ParseExact(ticket.TicketId, "N"),
            ticket.PoolName,
            ticket.Units,
            InstanceId.Parse(ticket.InstanceId),
            ticket.HolderKey,
            ticket.AcquiredAt,
            ticket.ExpiresAt)
        {
            FiberId = ticket.FiberOccurrence is null ? null : new FiberId(ticket.FiberOccurrence),
            ScopeId = ticket.ScopeOccurrence is null ? null : new ScopeId(ticket.ScopeOccurrence),
            ProviderGeneration = ticket.ProviderGeneration,
            ReviewDeadline = ticket.ReviewDeadline,
            ReviewMarked = ticket.ReviewMarked
        };

    private static ResourcePoolWaiter MaterializeWaiter(WaiterDocument waiter) =>
        new(
            Guid.ParseExact(waiter.WaiterId, "N"),
            InstanceId.Parse(waiter.InstanceId),
            waiter.HolderKey,
            waiter.Requirements
                .Select(requirement => new ResourcePoolRequirement(
                    requirement.PoolName,
                    requirement.Units))
                .ToArray(),
            waiter.RequestedAt,
            waiter.ExpiresAt)
        {
            FiberId = waiter.FiberOccurrence is null ? null : new FiberId(waiter.FiberOccurrence),
            ScopeId = waiter.ScopeOccurrence is null ? null : new ScopeId(waiter.ScopeOccurrence)
        };

    private static ResourcePoolReleaseEvidence MaterializeEvidence(
        ReleaseEvidenceDocument evidence) =>
        new(
            InstanceId.Parse(evidence.InstanceId),
            evidence.HolderKey,
            evidence.ProtectionToken is null
                ? null
                : LeaseProtectionToken.Parse(evidence.ProtectionToken),
            evidence.ReleasedAt,
            evidence.ConfirmationId is null
                ? null
                : StopConfirmationId.Create(evidence.ConfirmationId),
            evidence.ReleasedTickets.Select(MaterializeTicket).ToArray());

    private static ResourcePoolSnapshot ProviderSnapshot(
        GovernanceDocument state,
        PoolDocument pool)
    {
        var held = state.Tickets
            .Where(ticket => string.Equals(ticket.PoolName, pool.Name, StringComparison.Ordinal))
            .Select(MaterializeTicket)
            .ToArray();
        var waiters = state.Waiters
            .Where(waiter => waiter.Requirements.Any(requirement =>
                string.Equals(requirement.PoolName, pool.Name, StringComparison.Ordinal)))
            .Select(MaterializeWaiter)
            .ToArray();
        var byId = held.ToDictionary(ticket => ticket.TicketId.ToString("N"), StringComparer.Ordinal);
        return new ResourcePoolSnapshot(
            pool.Name,
            pool.CurrentCapacity,
            Math.Max(0, pool.CurrentCapacity - held.Sum(ticket => ticket.Count)),
            held,
            waiters)
        {
            ExpiredTickets = state.ExpiredTickets
                .Where(expired => byId.ContainsKey(expired.TicketId))
                .Select(expired => new ResourcePoolExpiredTicket(byId[expired.TicketId], expired.ExpiredAt))
                .ToArray()
        };
    }

    private static DurableResourcePoolSnapshot ManagementSnapshot(
        GovernanceDocument state,
        PoolDocument pool)
    {
        var tickets = state.Tickets
            .Where(ticket => string.Equals(ticket.PoolName, pool.Name, StringComparison.Ordinal))
            .ToArray();
        var reserved = tickets.Sum(ticket => ticket.Units);
        return new DurableResourcePoolSnapshot(
            ResourcePoolName.Create(pool.Name),
            pool.CurrentCapacity,
            reserved,
            Math.Max(0, reserved - pool.CurrentCapacity),
            state.Waiters.Count(waiter => waiter.Requirements.Any(requirement =>
                string.Equals(requirement.PoolName, pool.Name, StringComparison.Ordinal))),
            tickets.Select(ticket => ticket.ReviewDeadline)
                .Where(deadline => deadline is not null)
                .Min());
    }

    private static ResourcePoolAcquireRequest ValidateAndCopyAcquireRequest(ResourcePoolAcquireRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.HolderKey);
        ArgumentNullException.ThrowIfNull(request.HolderInstanceId);
        ArgumentNullException.ThrowIfNull(request.Requirements);
        var requirements = request.Requirements.ToArray();
        if (requirements.Length == 0)
        {
            throw new ArgumentException("At least one resource requirement is required.", nameof(request));
        }

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var requirement in requirements)
        {
            ArgumentNullException.ThrowIfNull(requirement);
            ArgumentException.ThrowIfNullOrWhiteSpace(requirement.PoolName);
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(requirement.Count, 0);
            if (!names.Add(requirement.PoolName))
            {
                throw new ArgumentException($"Resource pool '{requirement.PoolName}' occurs more than once.", nameof(request));
            }
        }

        return request with { Requirements = requirements };
    }

    private static DurableResourcePoolDefinition[] ValidateAndCopyOptions(
        DurableResourcePoolOptions candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(candidate.PartitionId);
        ArgumentNullException.ThrowIfNull(candidate.Pools);
        if (candidate.Pools.Any(pool => pool is null))
        {
            throw new ArgumentException("Durable resource pools cannot contain null.", nameof(candidate));
        }

        var copy = candidate.Pools
            .OrderBy(pool => pool.Name.Value, StringComparer.Ordinal)
            .ToArray();
        if (copy.Select(pool => pool.Name.Value).Distinct(StringComparer.Ordinal).Count() != copy.Length)
        {
            throw new ArgumentException("Durable resource-pool names must be unique.", nameof(candidate));
        }

        return copy;
    }

    private static InvalidOperationException SerializationFailure(string operation) =>
        new($"Durable resource governance {operation} could not serialize after repeated conflicts.");

    private static (
        GovernanceDocument State,
        TicketDocument[] Released,
        WaiterDocument[] Granted) ReleaseHolder(
        GovernanceDocument state,
        InstanceId holderInstanceId,
        string holderKey,
        DateTimeOffset releasedAt,
        string? confirmationId, AdmissionRead admissions, long governanceVersion, string? closingToken = null,
        DispositionReceipt? disposition = null)
    {
        var released = TicketsFor(state, holderInstanceId, holderKey);
        // Waiters enter the array under the partition's append fence, in committed request order.
        var remainingWaiters = state.Waiters
            .Where(waiter => !HolderMatches(waiter, holderInstanceId, holderKey))
            .ToArray();
        var working = state with
        {
            Tickets = state.Tickets.Except(released).ToArray(),
            Waiters = remainingWaiters,
            ReservationProvenance = state.ReservationProvenance.Where(p => !ProofHolderMatches(p, holderInstanceId, holderKey)).ToArray(),
            OwnershipConfirmations = state.OwnershipConfirmations.Where(p => !ProofHolderMatches(p, holderInstanceId, holderKey)).ToArray()
        };
        if (released.Length != 0 || closingToken is not null)
        {
            var token = closingToken ?? released.Select(ticket => ticket.ProtectionToken)
                .Distinct(StringComparer.Ordinal)
                .SingleOrDefault();
            working = working with
            {
                ReleaseEvidence =
                [
                    // Reusing a holder key cannot overwrite an earlier scoped receipt.
                    .. working.ReleaseEvidence.Where(candidate =>
                        candidate.ProtectionToken is not null ||
                        !string.Equals(
                            candidate.InstanceId,
                            holderInstanceId.ToString(),
                            StringComparison.OrdinalIgnoreCase) ||
                        !string.Equals(candidate.HolderKey, holderKey, StringComparison.Ordinal)),
                    new ReleaseEvidenceDocument(
                        holderInstanceId.ToString(),
                        holderKey,
                        token,
                        releasedAt,
                        confirmationId,
                        released,
                        disposition,
                        disposition is null ? null : OriginalGrant(state, token))
                ]
            };
        }

        var promotion = PromoteWaiters(working, releasedAt, admissions, governanceVersion);
        return (promotion.State, released, promotion.Granted);
    }

    private static (GovernanceDocument State, WaiterDocument[] Granted) PromoteWaiters(
        GovernanceDocument working, DateTimeOffset grantedAt, AdmissionRead admissions, long governanceVersion)
    {
        var granted = new List<WaiterDocument>();
        foreach (var waiter in working.Waiters)
        {
            // A stop or expiry makes the request ineligible, not withdrawn.
            // Its exact owner must remove it before any follower can reserve.
            if (waiter.ProtectionToken is { } token && !admissions.Allows(token)) break;
            var requirements = waiter.Requirements
                .Select(requirement => new ResourcePoolRequirement(requirement.PoolName, requirement.Units))
                .ToArray();
            var waiterRequest = new ResourcePoolAcquireRequest(
                InstanceId.Parse(waiter.InstanceId),
                waiter.HolderKey,
                requirements,
                waiter.RequestedAt,
                waiter.ExpiresAt)
            {
                FiberId = waiter.FiberOccurrence is null ? null : new FiberId(waiter.FiberOccurrence),
                ScopeId = waiter.ScopeOccurrence is null ? null : new ScopeId(waiter.ScopeOccurrence),
                ProtectionToken = waiter.ProtectionToken is null
                    ? null
                    : LeaseProtectionToken.Parse(waiter.ProtectionToken)
            };
            if (waiterRequest.ProtectionToken is { } pendingToken && admissions.CheckOwner &&
                (!admissions.Owners.TryGetValue(pendingToken.Value, out var selectedOwner) || !RequestMatchesProof(waiterRequest, selectedOwner))) break;
            if (!CanGrant(working, requirements))
            {
                break;
            }
            var (grantedState, _) = Grant(working, waiterRequest, grantedAt, admissions, governanceVersion);
            working = grantedState with
            {
                Waiters = grantedState.Waiters
                    .Where(candidate => !ReferenceEquals(candidate, waiter) &&
                        !string.Equals(candidate.WaiterId, waiter.WaiterId, StringComparison.Ordinal))
                    .ToArray()
            };
            granted.Add(waiter);
        }

        return (working, granted.ToArray());
    }

    private readonly record struct LoadedGovernanceState(
        long Version, GovernanceDocument State, string? Operation, ReadOnlyMemory<byte> Payload);

    private sealed record GovernanceEnvelope(
        string Kind,
        string Operation,
        GovernanceDocument State);

    private sealed record GovernanceDocument(
        PoolDocument[] Pools,
        TicketDocument[] Tickets,
        WaiterDocument[] Waiters,
        ExpiredTicketDocument[] ExpiredTickets,
        ResizeOperationDocument[] ResizeOperations,
        ReleaseEvidenceDocument[] ReleaseEvidence,
        ConfirmationBindingDocument[] ConfirmationBindings,
        LeaseProofDocument[] ReservationProvenance = null!,
        LeaseProofDocument[] OwnershipConfirmations = null!)
    {
        internal static GovernanceDocument Empty { get; } = new([], [], [], [], [], [], [], [], []);
    }

    private sealed record PoolDocument(
        string Name,
        int CreationCapacity,
        int CurrentCapacity,
        long? ReviewAfterTicks,
        long NextProviderGeneration);

    private sealed record TicketDocument(
        string TicketId,
        string PoolName,
        int Units,
        string InstanceId,
        string HolderKey,
        DateTimeOffset AcquiredAt,
        DateTimeOffset? ExpiresAt,
        string? FiberOccurrence,
        string? ScopeOccurrence,
        long ProviderGeneration,
        DateTimeOffset? ReviewDeadline,
        bool ReviewMarked,
        string? ProtectionToken);

    private sealed record WaiterDocument(
        string WaiterId,
        string InstanceId,
        string HolderKey,
        RequirementDocument[] Requirements,
        DateTimeOffset RequestedAt,
        DateTimeOffset? ExpiresAt,
        string? FiberOccurrence,
        string? ScopeOccurrence,
        string? ProtectionToken);

    private sealed record RequirementDocument(string PoolName, int Units);

    private sealed record ExpiredTicketDocument(string TicketId, DateTimeOffset ExpiredAt);

    private sealed record ResizeOperationDocument(
        string OperationId,
        string PoolName,
        int Capacity,
        DurableResourcePoolSnapshot? Snapshot = null);

    private sealed record ReleaseEvidenceDocument(
        string InstanceId,
        string HolderKey,
        string? ProtectionToken,
        DateTimeOffset ReleasedAt,
        string? ConfirmationId,
        TicketDocument[] ReleasedTickets,
        DispositionReceipt? Disposition = null,
        LeaseProofDocument? OriginalGrant = null);

    private sealed record ConfirmationBindingDocument(
        string ConfirmationId,
        string ProtectionToken);
}
