using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Errors;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Aggregates;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementCertification
{
    public enum Case
    {
        LeasedRetryWaitsForPhysicalReturn, LexicalScopeImpostor, FailedOutcomeQuarantinesBeforeMerge,
        CleanImmediateRetry, CleanDelayedRetry, SharedRuntimeDuplicateCompletesClean,
        RequiredBoundaryAndIndependentWDrift, ExpiryLosesToActiveLocalClaim,
        CancellationRetiresReadyAdmission, TerminationRetiresReadyAdmission,
        TerminalWinnerRejectsPreparedEntry, MixedFailedOwnerTerminalCleanup,
        BlockedThrottleExpiresBeforePhysicalReturn, TransferredThrottleExpiresBeforeEntry, TransferredThrottleTerminatedBeforeEntry, EntryValidationFailureAfterDeadline,
        RunnableLosesToLiveRuntimeScope
    }
    public sealed class Schedules : TheoryData<Case> { public Schedules() { foreach (var row in Enum.GetValues<Case>()) Add(row); } }
    public sealed class State
    {
        public string Role { get; set; } = "A";
        public int Value { get; set; }
        public List<string> Outcomes { get; set; } = [];
        public bool AfterMerge { get; set; }
    }
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public static async Task RunAsync(Func<IServiceCollection> services, Type? providerType, Case schedule)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        await using var f = new Fixture(services, deadline.Token, schedule);
        await f.InitializeAsync(providerType);
        switch (schedule)
        {
            case Case.LeasedRetryWaitsForPhysicalReturn: await RetryAsync(f); break;
            case Case.LexicalScopeImpostor: await LexicalAsync(f); break;
            case Case.FailedOutcomeQuarantinesBeforeMerge or Case.MixedFailedOwnerTerminalCleanup: await FailedBranchAsync(f); break;
            case Case.CleanImmediateRetry or Case.CleanDelayedRetry: await CleanRetryAsync(f); break;
            case Case.SharedRuntimeDuplicateCompletesClean: await SharedDuplicateAsync(f); break;
            case Case.RequiredBoundaryAndIndependentWDrift: await RequiredBoundaryAsync(f); break;
            case Case.ExpiryLosesToActiveLocalClaim: await ExpiryClaimRaceAsync(f); break;
            case Case.CancellationRetiresReadyAdmission or Case.TerminationRetiresReadyAdmission: await DirectTerminalAsync(f); break;
            case Case.TerminalWinnerRejectsPreparedEntry: await TerminalBeforeEntryAsync(f); break;
            case Case.EntryValidationFailureAfterDeadline: await EntryValidationFailureAsync(f); break;
            case Case.RunnableLosesToLiveRuntimeScope: await RunnableScopeCollisionAsync(f); break;
            case Case.BlockedThrottleExpiresBeforePhysicalReturn or Case.TransferredThrottleExpiresBeforeEntry or Case.TransferredThrottleTerminatedBeforeEntry: await ThrottleExpiryAsync(f); break;
            default: throw new ArgumentOutOfRangeException(nameof(schedule));
        }
    }

    private sealed record Physical(string Kind, int Pid, string Instance, string Operation, int Ordinal, string Token, long Order, bool PriorReturned);
    private sealed record NativeCut(ProviderCommitBatch Batch, long W, long G, string Governance);
    private sealed class Cut : Exception;
    private sealed class Gate : IDurableResourceLeaseCertificationGate
    {
        internal readonly ConcurrentQueue<DurableResourceLeaseCommitBarrierFact> Rows = new();
        internal Action<DurableResourceLeaseCommitBarrierFact>? OnFact;
        public ValueTask OnPostCommitAsync(DurableResourceLeaseCommitBarrierFact fact, CancellationToken cancellationToken = default)
        { Rows.Enqueue(fact); OnFact?.Invoke(fact); return ValueTask.CompletedTask; }
    }
    private sealed class Body(Fixture f) : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
        {
            var task = f.InvokeBodyAsync(context, token);
            if (context.State.Role == "A")
            {
                if (context.Execution.AttemptNumber == 1) f.FirstAuthorTask = task;
                else f.SecondAuthorTask = task;
                f.TaskRegistered.TrySetResult();
            }
            return new ValueTask<StepResult>(task);
        }
    }
    private sealed class AfterMerge(Fixture f) : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
        { Interlocked.Increment(ref f.AfterMergeCalls); context.State.AfterMerge = true; return ValueTask.FromResult<StepResult>(new StepResult.Completed()); }
    }

    private sealed class Fixture : IProviderCertificationFixture, IAsyncDisposable
    {
        private readonly Func<IServiceCollection> services;
        private readonly TimeSpan yReviewAfter;
        private readonly List<ServiceProvider> roots = [];
        internal readonly List<Task> Tasks = [];
        internal readonly List<Action> Finally = [];
        internal readonly CancellationToken Ct;
        internal readonly Case Schedule;
        internal bool Throttled => Schedule is Case.BlockedThrottleExpiresBeforePhysicalReturn or Case.TransferredThrottleExpiresBeforeEntry or Case.TransferredThrottleTerminatedBeforeEntry;
        internal readonly StructuredExecutionHostOptions Structured;
        internal readonly Clock Clock = new(DateTimeOffset.UnixEpoch.AddYears(60));
        internal readonly Gate Gate = new();
        internal readonly ResourceGovernancePartitionId Partition = ResourceGovernancePartitionId.Create("settlement-" + Guid.CreateVersion7().ToString("N"));
        internal readonly ServiceProvider Host;
        internal readonly DurableWorkflowDefinition<string> OwnerDefinition;
        internal readonly DurableWorkflowDefinition<string> RivalDefinition;
        internal InstanceId Owner = null!;
        internal InstanceId Rival = null!;
        internal DurableOwnedObligationState Lease = null!;
        internal ResourcePoolTicket[] Original = [];
        internal ResourcePoolTicket[] EligibleTerminalTickets = [];
        internal Action? BeforeBodyFactory;
        internal GovernanceReadProbe? GovernanceProbe;
        internal DurableDriverBudget? Budget; // For the next actor.
        internal string? Operation;
        internal DateTimeOffset Deadline1;
        internal Task<StepResult>? FirstAuthorTask;
        internal Task<StepResult>? SecondAuthorTask;
        internal readonly TaskCompletionSource FirstEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource SecondEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource TaskRegistered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource TimeoutObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource FirstReturn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource SecondReturn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ConcurrentQueue<Physical> Physical = new();
        internal readonly ConcurrentQueue<(int Ordinal, string Operation, string Token, string Phase)> Effects = new();
        internal readonly ConcurrentDictionary<Guid, Guid> RejectionReceipts = new();
        internal readonly ConcurrentQueue<(long Order, bool Returned, ProviderCommitBatch Batch)> RetryProposals = new();
        internal readonly ConcurrentDictionary<string, (long W, DateTimeOffset At)> QuarantineEntries = new(StringComparer.Ordinal);
        internal int OwnerCalls, RivalCalls, LiveCalls, MaximumLive, MergeCalls, AfterMergeCalls;
        internal long Sequence;
        public IWorkflowEventStore EventStore => Host.GetRequiredService<IWorkflowEventStore>();
        public IWorkflowInboxStore InboxStore => Host.GetRequiredService<IWorkflowInboxStore>();
        public IWorkflowStartIdempotencyStore StartIdempotencyStore => Host.GetRequiredService<IWorkflowStartIdempotencyStore>();
        public IWorkflowOutboxStore OutboxStore => Host.GetRequiredService<IWorkflowOutboxStore>();
        public IWorkflowProjectionStore ProjectionStore => Host.GetRequiredService<IWorkflowProjectionStore>();
        internal IResourcePoolStore Pools => Host.GetRequiredService<IResourcePoolStore>();
        internal IDurableResourceGovernanceStore Governance => Host.GetRequiredService<IDurableResourceGovernanceStore>();

        internal Fixture(Func<IServiceCollection> services, CancellationToken ct, Case schedule, TimeSpan? yReviewAfter = null,
            bool nestedLease = false, bool withDeadline = false)
        {
            this.services = services; Ct = ct; Schedule = schedule; this.yReviewAfter = yReviewAfter ?? TimeSpan.FromHours(1);
            Structured = new StructuredExecutionHostOptions { MaxConcurrentExecutionPathsPerInstance = 2,
                StepThrottles = Throttled ? [StepExecutionThrottle.For<Body>(1)] : [] };
            Gate.OnFact = fact => { if (Owner is null) Owner = fact.InstanceId; };
            Host = Root();
            if (schedule == Case.EntryValidationFailureAfterDeadline)
                GovernanceProbe = new((ICheckpointGuardedResourceGovernanceStore)Host.GetRequiredService<IDurableResourceGovernanceStore>());
            var request = Request();
            if (nestedLease || schedule is Case.FailedOutcomeQuarantinesBeforeMerge or Case.MixedFailedOwnerTerminalCleanup)
            {
                var parent = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => new State());
                if (withDeadline) parent.CompleteWithin(TimeSpan.FromMinutes(2));
                OwnerDefinition = parent.Parallel<string>(branches => branches
                        .Branch<State>(AuthoredBranchId.Create("failed"), _ => new State(),
                            branch => branch.AcquireResources(request, lease => lease.Then<Body>().WithStepTimeout(Timeout).Return(_ => "unreachable")))
                        .Branch<State>(AuthoredBranchId.Create("sibling"), _ => new State(), branch => branch.Return(_ => "ok")))
                    .WhenAllOutcomes((parent, outcomes) =>
                    {
                        Interlocked.Increment(ref MergeCalls);
                        return new State { Outcomes = outcomes.Select(row => row switch
                        {
                            BranchOutcome<string>.Failed failure => $"{failure.BranchId.Value}:failure:{failure.Failure.Code}",
                            BranchOutcome<string>.Succeeded success => $"{success.BranchId.Value}:success:{success.Result}",
                            _ => throw new InvalidOperationException("Unknown branch outcome.")
                        }).ToList() };
                    }).Then<AfterMerge>().End().Build();
            }
            else
            {
                var builder = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial).Init<string>(_ => new State());
                builder.AcquireResources(request, lease =>
                {
                    var step = lease.Then<Body>().WithStepTimeout(Timeout);
                    if (schedule is Case.LeasedRetryWaitsForPhysicalReturn or Case.CleanImmediateRetry) step.WithRetry(2);
                    if (schedule == Case.CleanDelayedRetry) step.WithRetry(2, TimeSpan.FromSeconds(5));
                });
                if (schedule == Case.LexicalScopeImpostor) builder.AcquireResources(request, lease => lease.Then<Body>());
                OwnerDefinition = builder.End().Build();
            }
            var rival = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
                .Init<string>(_ => new State { Role = "B" });
            // AC-653. A pending physical permit spends only the workflow budget.
            // The two transferred-permit schedules retain a full step budget after grant.
            if (schedule == Case.BlockedThrottleExpiresBeforePhysicalReturn) rival.CompleteWithin(Timeout);
            RivalDefinition = rival.AcquireResources(request, lease =>
            {
                var step = lease.Then<Body>();
                if (Throttled) step.WithStepTimeout(Timeout);
            }).End().Build();
        }
        private static ResourceLeaseRequest Request() => ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(ResourcePoolName.Create("X")), ResourceLeaseRequirement.Require(ResourcePoolName.Create("Y"), 2));
        internal ServiceProvider Root()
        {
            var collection = services().AddSingleton<TimeProvider>(Clock.TimeProvider).AddSingleton(this)
                .AddTransient(_ => { BeforeBodyFactory?.Invoke(); return new Body(this); }).AddTransient<AfterMerge>();
            if (Schedule is Case.CleanImmediateRetry or Case.CleanDelayedRetry)
                ProtectedEffectProbe.Register(collection, typeof(Body), (correlation, _) =>
                    ValueTask.FromResult<(string, Guid)?>(RejectionReceipts.TryGetValue(correlation, out var receipt)
                        ? ("Rejected", receipt) : null));
            if (GovernanceProbe is not null) collection.AddSingleton<IDurableResourceGovernanceStore>(GovernanceProbe);
            collection.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = Structured,
                ResourcePools = new DurableResourcePoolOptions { PartitionId = Partition, Pools =
                    [DurableResourcePoolDefinition.Create(ResourcePoolName.Create("X"), Throttled ? 2 : 1, TimeSpan.FromHours(1)),
                     DurableResourcePoolDefinition.Create(ResourcePoolName.Create("Y"), Throttled ? 4 : 2, yReviewAfter),
                     .. Schedule == Case.MixedFailedOwnerTerminalCleanup ? new[] { DurableResourcePoolDefinition.Create(ResourcePoolName.Create("Z"), 1, TimeSpan.FromHours(1)) } : []] }
            });
            var host = collection.BuildServiceProvider(); roots.Add(host); return host;
        }
        internal Actor Actor(DurableCommandRuntime? shared = null) => new(this, shared);
        internal async Task InitializeAsync(Type? providerType)
        {
            if (providerType is not null) await Host.GetServices<IHostedService>().Single(row => row.GetType().Assembly == providerType.Assembly).StartAsync(Ct);
            await Pools.GetPoolAsync("X", Ct);
            var prior = new ResourcePoolAcquireRequest(InstanceId.Parse(Guid.CreateVersion7().ToString()), "prior", [new("X", 1)], Clock.Now, null);
            Assert.Equal(ResourcePoolAcquireStatus.Granted, (await Pools.AcquireAsync(prior, Ct)).Status);
            await Pools.ReleaseAsync(new(prior.HolderInstanceId, prior.HolderKey, Clock.Now), Ct);
        }
        internal async Task<StepResult> InvokeBodyAsync(StepContext<State> context, CancellationToken token)
        {
            if (context.State.Role == "B")
            {
                Interlocked.Increment(ref RivalCalls);
                Physical.Enqueue(new("rival-entry", Environment.ProcessId, context.Execution.WorkflowInstanceId.ToString(), context.Execution.OperationId.Value,
                    context.Execution.AttemptNumber, context.ResourceLease!.ProtectionToken.Value, Interlocked.Increment(ref Sequence), false));
                context.State.Value = 2;
                Physical.Enqueue(new("rival-return", Environment.ProcessId, context.Execution.WorkflowInstanceId.ToString(), context.Execution.OperationId.Value,
                    context.Execution.AttemptNumber, context.ResourceLease.ProtectionToken.Value, Interlocked.Increment(ref Sequence), false));
                return new StepResult.Completed();
            }
            var ordinal = context.Execution.AttemptNumber; Interlocked.Increment(ref OwnerCalls);
            if (!(ordinal == 1 && Schedule is Case.CleanImmediateRetry or Case.CleanDelayedRetry))
                Effects.Enqueue((ordinal, context.Execution.OperationId.Value, context.ResourceLease!.ProtectionToken.Value, "performed"));
            var live = Interlocked.Increment(ref LiveCalls); MaximumLive = Math.Max(MaximumLive, live);
            Physical.Enqueue(new("entry", Environment.ProcessId, context.Execution.WorkflowInstanceId.ToString(), context.Execution.OperationId.Value,
                ordinal, context.ResourceLease!.ProtectionToken.Value, Interlocked.Increment(ref Sequence), FirstAuthorTask?.IsCompleted == true));
            try
            {
                var checkpoint = (await EventStore.LoadCheckpointAsync(context.Execution.WorkflowInstanceId, Ct)).Value;
                var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
                var fiber = Assert.Single(envelope.Fibers, row => row.AttemptInFlight);
                if (ordinal == 1)
                {
                    Owner = context.Execution.WorkflowInstanceId; Operation = context.Execution.OperationId.Value;
                    Lease = Assert.Single(envelope.OwnedObligations, row => row.ProtectionToken == context.ResourceLease.ProtectionToken.Value);
                    Original = await TicketsAsync(Owner); Deadline1 = fiber.TimeoutDeadline!.Value;
                    Assert.Equal(2, Original.Length); Assert.Equal(new[] {1,2}, Original.Select(row => row.Count));
                    Assert.NotEqual(Original[0].ProviderGeneration, Original[1].ProviderGeneration);
                    using var registration = token.Register(() => TimeoutObserved.TrySetResult());
                    FirstEntered.TrySetResult();
                    if (Schedule is Case.CleanImmediateRetry or Case.CleanDelayedRetry)
                    {
                        Assert.True(RejectionReceipts.TryAdd(ProtectedEffectProbe.Correlation, Guid.NewGuid()));
                        return new StepResult.Failed(new WorkflowLifecycleException("Definite pre-effect failure for a clean retry."));
                    }
                    if (Schedule != Case.LexicalScopeImpostor) await FirstReturn.Task; // Intentionally ignores cancellation.
                    context.State.Value = 9999;
                }
                else
                {
                    Assert.Equal(2, ordinal); Assert.Equal(Operation, context.Execution.OperationId.Value);
                    Assert.Equal(Lease.ProtectionToken, context.ResourceLease.ProtectionToken.Value);
                    SecondEntered.TrySetResult(); await SecondReturn.Task;
                    context.State.Value = 2;
                }
                return new StepResult.Completed();
            }
            finally
            {
                Physical.Enqueue(new("physical-finally", Environment.ProcessId, context.Execution.WorkflowInstanceId.ToString(), context.Execution.OperationId.Value,
                    ordinal, context.ResourceLease.ProtectionToken.Value, Interlocked.Increment(ref Sequence), false));
                Effects.Enqueue((ordinal, context.Execution.OperationId.Value, context.ResourceLease.ProtectionToken.Value, "finished"));
                Interlocked.Decrement(ref LiveCalls);
            }
        }
        internal async Task<ResourcePoolTicket[]> TicketsAsync(InstanceId instance) => (await Pools.ListPoolsAsync(Ct)).SelectMany(pool => pool.HeldTickets).Where(row => row.HolderInstanceId.Equals(instance) &&
            !(Schedule == Case.MixedFailedOwnerTerminalCleanup && instance.Equals(Owner) && Lease is not null && row.HolderKey != Lease.HolderKey)).OrderBy(row => row.PoolName).ToArray();
        internal async Task<CheckpointWrite> CheckpointAsync() => (await EventStore.LoadCheckpointAsync(Owner, Ct)).Value;
        internal Task<IReadOnlyList<WorkflowEvent>> HistoryAsync() => EventStore.LoadTailAsync(new(Owner), StreamVersion.Empty, Ct);
        internal async Task<StreamVersion> VersionAsync() => (await new DurableAggregateLoader(EventStore).LoadAsync(Owner, Ct)).StreamVersion;
        internal async Task ObserveAsync(string phase)
        {
            var checkpoint = await CheckpointAsync(); var governance = await Governance.LoadLatestAsync(Partition, Ct);
            var aggregate = await new DurableAggregateLoader(EventStore).LoadAsync(Owner, Ct);
            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase, W = aggregate.StreamVersion.Value, aggregate.ParkReason, aggregate.ErrorSummary, aggregate.Status,
                checkpointW = checkpoint.StreamVersion.Value, G = governance.Version, workflow = Encoding.UTF8.GetString(checkpoint.Payload),
                governance = Encoding.UTF8.GetString(governance.Record!.Payload.Span), physical = Physical.ToArray(), effects = Effects.Select(row => new { row.Ordinal, row.Operation, row.Token, row.Phase }).ToArray(), OwnerCalls, RivalCalls, MergeCalls, AfterMergeCalls }));
        }
        public async ValueTask DisposeAsync()
        {
            FirstReturn.TrySetResult(); SecondReturn.TrySetResult(); foreach (var release in Finally) release();
            foreach (var task in Tasks) { try { await task; } catch (Exception) { } }
            foreach (var host in roots.AsEnumerable().Reverse()) await host.DisposeAsync();
        }
    }

    private sealed class SegmentObserver(Actor actor) : IDurableDriverObserver
    {
        public ValueTask OnSegmentCompletedAsync(DurableDriverSegmentObservation observation, CancellationToken cancellationToken)
        { actor.Segment?.Invoke(observation); return ValueTask.CompletedTask; }
        public ValueTask OnContinuationStartedAsync(DurableContinuationObservation observation, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class Actor
    {
        internal readonly Fixture Fixture;
        internal readonly ServiceProvider Host;
        internal readonly DurableHandoffPortProbe Port;
        internal readonly DurableWorkflowRuntime Runtime;
        internal readonly DurableCommandRuntime CommandRuntime;
        internal readonly DurableCommandProcessor Processor;
        internal readonly DurableDefinitionRegistry Definitions;
        internal readonly ConcurrentQueue<NativeCut> Cuts = new();
        internal Func<ProviderCommitBatch, CancellationToken, Task>? Before { get; set; }
        internal Func<NativeCut, CancellationToken, Task>? After;
        internal Action<DurableDriverSegmentObservation>? Segment;
        internal Actor(Fixture f, DurableCommandRuntime? shared)
        {
            Fixture = f; Host = f.Root(); Port = new(f) { Inner = f.EventStore };
            Port.Append = async (batch, token) =>
            {
                if (batch.Checkpoint?.LastStepPath?.EndsWith(":retry:2", StringComparison.Ordinal) == true)
                    f.RetryProposals.Enqueue((Interlocked.Increment(ref f.Sequence), f.FirstAuthorTask?.IsCompleted == true, batch));
                if (Before is { } before) await before(batch, token);
                var quarantines = batch.Checkpoint is { ContentType: DurableExecutionEnvelopeV2.ContentType } proposed
                    ? DurableExecutionEnvelopeV2.Deserialize(proposed.Payload).OwnedObligations
                        .Where(row => row.LeasePhase == "Quarantined" && row.ProtectionToken is not null).ToArray() : [];
                var prior = quarantines.Length == 0 ? null : (await f.EventStore.LoadCheckpointAsync(batch.Checkpoint!.InstanceId, token)).Value;
                var result = await f.EventStore.AppendAsync(batch, token);
                if (result.IsSuccess)
                {
                    foreach (var quarantine in quarantines)
                    {
                        var previous = Assert.Single(DurableExecutionEnvelopeV2.Deserialize(prior!.Payload).OwnedObligations,
                            row => row.ProtectionToken == quarantine.ProtectionToken);
                        if (previous.LeasePhase == "Quarantined")
                            Assert.Equal(previous.LeaseQuarantinedAt, quarantine.LeaseQuarantinedAt);
                        else
                        {
                            Assert.Equal(prior.StreamVersion, batch.ExpectedVersion);
                            var at = Assert.Single(batch.Events.Select(row => row.OccurredAt).Distinct());
                            Assert.True(quarantine.LeaseQuarantinedAt == at, "R07.NativeQuarantineTransitionStamp:");
                            Assert.True(f.QuarantineEntries.TryAdd(quarantine.ProtectionToken!, (result.Value.NewVersion.Value, at)));
                            TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase = "R07-native-Q-entry",
                                quarantine.ProtectionToken, priorPhase = previous.LeasePhase, priorW = prior.StreamVersion.Value,
                                W = result.Value.NewVersion.Value, at, events = batch.Events.Select(row => new { row.EventId, row.OccurredAt }),
                                persistedAt = quarantine.LeaseQuarantinedAt, path = batch.Checkpoint?.LastStepPath }));
                        }
                    }
                    var g = await f.Governance.LoadLatestAsync(f.Partition, token);
                    var cut = new NativeCut(batch, result.Value.NewVersion.Value, g.Version, Encoding.UTF8.GetString(g.Record!.Payload.Span)); Cuts.Enqueue(cut);
                    if (After is { } after) await after(cut, token);
                }
                return result;
            };
            CommandRuntime = shared ?? new DurableCommandRuntime(Port, Host.GetRequiredService<IResourcePoolStore>());
            // Parent takeover uses the registered host. Its activation must match
            // the submitting root even for a default (unattested) protected step.
            var bound = f.Schedule is Case.CleanImmediateRetry or Case.CleanDelayedRetry or Case.FailedOutcomeQuarantinesBeforeMerge;
            Definitions = new DurableDefinitionRegistry(f.Structured, Host)
            {
                Contracts = bound ? Host.GetRequiredService<DurableContractBindings>() : null
            };
            Processor = new DurableCommandProcessor(CommandRuntime)
            {
                LeaseCertificationGate = f.Gate,
                Definitions = bound ? Definitions : null
            };
            Runtime = new DurableWorkflowRuntime(Processor, Definitions, f.Clock.TimeProvider,
                driverBudget: f.Budget ?? (f.Schedule is Case.RequiredBoundaryAndIndependentWDrift or Case.ExpiryLosesToActiveLocalClaim or Case.CancellationRetiresReadyAdmission or Case.TerminationRetiresReadyAdmission or Case.TerminalWinnerRejectsPreparedEntry or Case.EntryValidationFailureAfterDeadline or Case.RunnableLosesToLiveRuntimeScope ? new(1, TimeSpan.FromSeconds(30)) : null),
                projectionStore: f.ProjectionStore, driverObserver: new SegmentObserver(this));
            Runtime.RegisterDefinition(f.OwnerDefinition); Runtime.RegisterDefinition(f.RivalDefinition);
        }
    }
}
