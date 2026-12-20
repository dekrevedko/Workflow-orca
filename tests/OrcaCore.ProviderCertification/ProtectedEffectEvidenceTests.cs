using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

[Trait("AC", "AC-671")]
public sealed class ProtectedEffectEvidenceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemoteReturnPrecedesRetryBudgetAndLostActivityNeverGrantsRedispatch(bool restore)
    {
        var instance = InstanceId.Parse(Guid.NewGuid().ToString());
        var now = DateTimeOffset.UnixEpoch;
        var row = new InstanceAuthority { Store = Guid.NewGuid(), Instance = instance.Value };
        var author = Assert.IsType<ExecutionGrant>(row.Take(Guid.NewGuid(), "job", now, InstanceControl.None));
        const string operation = "job:submit";
        ProviderCommitBatch Admission(ExecutionGrant owner, int ordinal) => new()
        {
            StreamId = new(instance), Owner = owner, ExpectedVersion = StreamVersion.Empty,
            OwnerCurrentAttempts = new Dictionary<string, AttemptPosition>
            {
                [operation] = new(0, ordinal, now.AddSeconds(5)) { DispatchAdmitted = false }
            }
        };
        var original = Admission(author, 1);
        Assert.True(row.Allows(original, now));
        row.Committed(original);
        var dispatch = new PhysicalDispatch(Guid.NewGuid(), author, 0, operation, 1, true, now.AddSeconds(5))
            { EvidenceCorrelation = Guid.NewGuid() };
        Assert.True(row.Admit(dispatch, now));
        var lost = row.Activity[dispatch.Id];
        row.Activity.Remove(dispatch.Id);
        Assert.False(row.Admit(dispatch with { Id = Guid.NewGuid(), EvidenceCorrelation = Guid.NewGuid() }, now));
        row.Activity.Add(dispatch.Id, lost);

        // Both the step and its grant expired. Resource fencing and elapsed time do
        // not terminate an old body running on a muted host.
        now = now.AddSeconds(35);
        var replacement = Assert.IsType<ExecutionGrant>(row.Take(Guid.NewGuid(), "job", now, InstanceControl.None));
        Assert.False(row.IsActive(now));
        // A recovered timeout may elect retry eligibility, but no admission clock.
        var eligible = original with
        {
            Owner = replacement,
            OwnerCurrentAttempts = new Dictionary<string, AttemptPosition>
            {
                [operation] = new(0, 1, null) { AwaitingRetry = true }
            }
        };
        Assert.True(row.Allows(eligible, now));
        row.Committed(eligible);
        row = System.Text.Json.JsonSerializer.Deserialize(
            System.Text.Json.JsonSerializer.Serialize(row, InstanceAuthorityJson.Default.InstanceAuthority),
            InstanceAuthorityJson.Default.InstanceAuthority)!;
        Assert.True(row.Attempts![operation].AwaitingRetry);
        Assert.False(row.CanAdmitProtectedAttempt(operation, 0, 2));
        Assert.False(row.Allows(Admission(replacement, 2), now));
        Assert.False(row.RecordReturn(dispatch with { EvidenceCorrelation = Guid.NewGuid() }, now));
        Assert.False(row.Allows(Admission(replacement, 2), now));
        now = now.AddSeconds(12);
        Assert.True(row.RecordReturn(dispatch, now));
        if (restore)
        {
            // Rotate an isolated, reconciled authority. The persisted admission and
            // matching return retain their original incarnation, never a fresh grant.
            row.Store = Guid.NewGuid();
            row.Current = null;
            replacement = Assert.IsType<ExecutionGrant>(row.Take(Guid.NewGuid(), "job", now, InstanceControl.None));
            var inherited = row.Activity[dispatch.Id];
            row.Activity[dispatch.Id] = inherited with { Returned = null };
            Assert.False(row.RecordReturn(dispatch, now));
            Assert.False(row.CanAdmitProtectedAttempt(operation, 0, 2));
            row.Activity[dispatch.Id] = inherited with
            {
                Dispatch = dispatch with { Grant = dispatch.Grant with { Store = row.Store } }
            };
            Assert.False(row.CanAdmitProtectedAttempt(operation, 0, 2));
            row.Activity[dispatch.Id] = inherited;
            Assert.False(row.RecordReturn(dispatch, now));
        }
        Assert.True(row.Owns(replacement, now));
        Assert.True(row.CanAdmitProtectedAttempt(operation, 0, 2));
        var retry = Admission(replacement, 2);
        Assert.True(row.Allows(retry, now));
        row.Committed(retry);
        Assert.Equal(now.AddSeconds(5), row.Attempts![operation].Deadline);
        Assert.True(row.Admit(dispatch with { Id = Guid.NewGuid(), Grant = replacement, Attempt = 2,
            Deadline = now.AddSeconds(5), EvidenceCorrelation = Guid.NewGuid() }, now));
    }

    private static readonly ProtectedEffectIssuer Issuer = new("protected-test", 1, "job-lifetime-v1");
    private static readonly ResourcePoolName Pool = ResourcePoolName.Create("job");
    private static readonly WorkflowEventContract Report =
        WorkflowEventContract.Create(EventName.Create("job-report"), EventContractVersion.Initial);

    private sealed class Job(bool dynamicWait, string fault) : IProtectedEffectReader
    {
        internal int Submissions;
        internal Guid Accepted;
        internal Guid Verified;
        internal bool DynamicWait => dynamicWait;
        public ProtectedEffectIssuer Issuer => ProtectedEffectEvidenceTests.Issuer;

        public ValueTask<ProtectedEffectEvidence?> ReadAsync(ProtectedEffectQuery lookup, CancellationToken token)
        {
            var d = lookup;
            if (lookup.Submission is null && d.Correlation == Accepted)
                return new(new ProtectedEffectEvidence(Issuer, Accepted, d.OccurrenceDigest,
                    ProtectedEffectVerdict.Accepted, "accepted", "jobs/7/accepted", "7"));
            if (lookup.Submission?.Correlation != Accepted || d.Correlation != Verified)
                return new((ProtectedEffectEvidence?)null);
            return new(new ProtectedEffectEvidence(
                fault == "issuer" ? Issuer with { Version = 2 } : Issuer,
                fault == "correlation" ? Accepted : Verified,
                fault == "group" ? "wrong" : d.OccurrenceDigest, ProtectedEffectVerdict.Terminal,
                fault == "reused" ? "accepted" : "terminal",
                fault == "reused" ? "jobs/7/accepted" : "jobs/7/terminal", fault == "incarnation" ? "8" : "7",
                fault == "submission" ? Verified : Accepted));
        }
    }

    private sealed class Submit(Job job) : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            job.Submissions++;
            job.Accepted = ProtectedEffectQuery.CurrentCorrelation;
            return ValueTask.FromResult<StepResult>(job.DynamicWait
                ? new StepResult.WaitForEvent(Report, CorrelationId.Create("7")) : new StepResult.Completed());
        }
    }

    private sealed class Check(Job job) : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken token)
        {
            Assert.NotNull(context.ResumedEvent);
            job.Verified = ProtectedEffectQuery.CurrentCorrelation;
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private static DurableWorkflowDefinition<int, int> Build(bool dynamicWait)
    {
        var start = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial).Init<int>(i => i);
        var request = ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Pool));
        return dynamicWait
            ? start.AcquireResources(request, body => body.Then<Submit>().Then<Check>()).End(s => s.Value).Build()
            : start.AcquireResources(request, body => body.Then<Submit>()
                .Wait(Report, _ => CorrelationId.Create("7")).Then<Check>()).End(s => s.Value).Build();
    }

    private static ServiceProvider Worker(IServiceProvider store, Job job, DurableWorkflowDefinition<int, int> definition,
        bool adapter = true, string? digest = null, ProtectedEffectPolicy? policy = null)
    {
        var workflow = store.GetRequiredService<IWorkflowEventStore>();
        var governance = store.GetRequiredService<IDurableResourceGovernanceStore>();
        var services = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider()
            .AddSingleton(workflow.GetType(), workflow).AddSingleton(governance.GetType(), governance)
            .AddSingleton(job).AddTransient<Submit>().AddTransient<Check>()
            .AddSingleton(policy ?? new ProtectedEffectPolicy(typeof(Submit),
                Issuer with { Digest = digest ?? Issuer.Digest }, typeof(Check)));
        if (adapter) services.AddSingleton<IProtectedEffectReader>(job);
        services.AddOrcaCoreEventReader(Report);
        services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new()
            {
                PartitionId = ResourceGovernancePartitionId.Create("external-work"),
                Pools = [DurableResourcePoolDefinition.Create(Pool, 1, TimeSpan.FromHours(1))]
            }
        }).AddWorkflow(definition);
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData(false, "valid")]
    [InlineData(true, "valid")]
    [InlineData(false, "cancel")]
    [InlineData(true, "cancel")]
    [InlineData(false, "issuer")]
    [InlineData(false, "correlation")]
    [InlineData(true, "group")]
    [InlineData(true, "incarnation")]
    [InlineData(true, "submission")]
    [InlineData(true, "reused")]
    public async Task ValidationAfterHandoffMustReferToTheOriginalAcceptedWork(bool dynamicWait, string fault)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var definition = Build(dynamicWait);
        var job = new Job(dynamicWait, fault);
        await using var first = Worker(store, job, definition);
        var handle = first.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
        var started = (await handle.StartOrGetAsync(7, StartIdempotencyKey.Create("job"), ct)).GetHandleOrThrow();
        var id = started.InstanceId;
        var events = first.GetRequiredService<IWorkflowEventStore>();
        async Task<DurableOwnedObligationState> LeaseAsync() => Assert.Single(DurableExecutionEnvelopeV2
            .Deserialize((await events.LoadCheckpointAsync(id, ct)).Value.Payload).OwnedObligations,
            lease => lease.ProtectionToken is not null);
        Assert.Single((await started.GetSnapshotAsync(ct)).ActiveWaits);
        var before = await LeaseAsync();
        var accepted = Assert.Single(before.ProtectedEffects!.PendingExternalWork);
        Assert.Equal(job.Accepted, accepted.Dispatch.Correlation);
        Assert.Equal("7", accepted.ExternalIncarnation);

        await using var replacement = Worker(store, job, definition);
        var remote = await replacement.GetRequiredService<IWorkflowDefinitionRegistry>()
            .GetRequiredHandle(definition.Reference).GetInstanceAsync(id, ct);
        if (fault == "cancel")
            Assert.Equal(WorkflowCancellationRequestStatus.Requested, await remote.RequestCancellationAsync(ct));
        else
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(
                await replacement.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(
                    WorkflowInboundEvent.Create(Report, EventId.Create("completed"), CorrelationId.Create("7"),
                        null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(id)), ct));
        for (var i = 0; i < 12 && (await remote.GetSnapshotAsync(ct)).CompletedAt is null; ++i)
            await replacement.GetRequiredService<DurableWorkflowRuntime>().DriveAsync(id, ct);
        Assert.NotNull((await remote.GetSnapshotAsync(ct)).CompletedAt);
        Assert.Equal(1, job.Submissions);
        var after = await LeaseAsync();
        Assert.Equal(before.ProtectionToken, after.ProtectionToken);
        Assert.Equal(fault == "valid" ? "Released" : "Quarantined", after.LeasePhase);
        if (fault == "valid")
        {
            Assert.Empty(after.ProtectedEffects!.PendingExternalWork);
            var terminal = Assert.Single(after.ProtectedEffects.Observations, o => o.Verdict == "Terminal");
            Assert.Equal(accepted.Dispatch.Correlation, terminal.SubmissionCorrelation);
            Assert.NotEqual(accepted.Dispatch.DispatchId, terminal.Dispatch.DispatchId);
        }
        else Assert.Equal(accepted, Assert.Single(after.ProtectedEffects!.PendingExternalWork));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExplicitPolicyMustResolveTheDeclaredProtectedStep(bool stalePath)
    {
        await using var store = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var definition = Build(false);
        var policy = new ProtectedEffectPolicy(stalePath ? typeof(Submit) : typeof(Job), Issuer,
            Path: stalePath ? "root/1/lease/99" : null,
            Definition: definition.DefinitionId, Version: definition.DefinitionVersion);
        await using var invalid = Worker(store, new Job(false, "valid"), definition, policy: policy);
        var error = Assert.Throws<InvalidOperationException>(() =>
            invalid.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference));
        Assert.Contains("No protected step matches", error.Message);
    }

    [Fact]
    public async Task PathCannotSilentlyFallBackToEngineOnlyEvidence()
    {
        await using var store = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var definition = Build(false);
        var policy = new ProtectedEffectPolicy(typeof(Submit), Issuer, Path: "root/1/lease/99");
        await using var invalid = Worker(store, new Job(false, "valid"), definition, policy: policy);
        var error = Assert.Throws<ArgumentException>(() =>
            invalid.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference));
        Assert.Contains("requires a definition and version", error.Message);
    }

    [Fact]
    public async Task MissingAdapterDefersExecutionAndPolicyChangesConflict()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var store = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var definition = Build(false);
        var job = new Job(false, "valid");
        await using var unsupported = Worker(store, job, definition, adapter: false);
        var handle = unsupported.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
        var deferred = (await handle.StartOrGetAsync(7, StartIdempotencyKey.Create("job"), ct)).GetHandleOrThrow();
        Assert.Empty(unsupported.GetRequiredService<DurableWorkflowRuntime>().Capabilities!.Executions);
        Assert.Equal(0, job.Submissions);
        await using var wrong = Worker(store, job, definition, digest: "changed");
        Assert.Throws<WorkflowDefinitionRegistrationConflictException>(() =>
            wrong.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference));
        await using var eligible = Worker(store, job, definition);
        await eligible.GetRequiredService<DurableWorkflowRuntime>().DriveAsync(deferred.InstanceId, ct);
        Assert.Equal(1, job.Submissions);
    }
}
