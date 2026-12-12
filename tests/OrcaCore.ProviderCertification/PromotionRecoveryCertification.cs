using System.Collections.Concurrent;
using System.Text.Json;
using System.Data.Common;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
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

public static partial class PromotionRecoveryCertification
{
    public static async Task ColdSweepAsync(Func<IServiceCollection> provider, Type providerType,
        Func<DbConnection> connect, string schema, bool sqlServer)
    {
        await using var f = new Fixture(provider, providerType, connect, schema, sqlServer);
        var setup = await f.RootAsync("setup");
        var producer = await f.RootAsync("producer");
        var a = await f.StartAsync(setup, "a", 1);
        await f.DriveToWaitAsync(setup, a);
        var original = Ticket(await f.PoolAsync(setup), a);
        var b = await f.StartAsync(setup, "b", 1);
        await f.DriveToQueuedAsync(setup, b);
        await f.DrainSetupAsync(setup);
        var queued = await f.ReadAsync(setup, b);
        var pending = RequirePending(queued);
        Assert.Empty(queued.Acquired);
        Assert.Empty(f.Work.For(b));
        await f.RequireNoContinueAsync(setup);

        await f.ResizeAsync(producer, 2);
        var promoted = await f.ReadAsync(setup, b);
        var ticket = Ticket(promoted.Pool, b);
        Assert.Equal(original, Ticket(promoted.Pool, a));
        AssertPromotion(queued, promoted, pending, ticket);
        Assert.Equal(pending.Owner, producer.RequireHint());
        await f.RequireNoContinueAsync(setup);
        await producer.DisposeAsync();

        var recovery = await f.RootAsync("cold-sweep", b);
        Assert.NotSame(producer.Reader, recovery.Reader);
        Assert.False(recovery.Reader.TryPeek(out _));
        await recovery.StartAsync(SweepService);
        var candidate = await RequireProposalAsync(recovery, recovery.Log.Sweep.Task, "P05.ColdSweepAdopted", f.Token);
        var result = await recovery.Probe.Returned.Task.WaitAsync(f.Token);
        await recovery.Log.Sweep.Task.WaitAsync(f.Token);
        await recovery.StopAsync();
        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Message : null);
        var continuation = AssertCandidate(candidate, queued.W, pending, ticket);
        await f.AssertCommittedAsync(setup, b, candidate, continuation, result.Value.NewVersion, 1);
        Assert.Empty(f.Work.For(b));

        var pump = await f.RootAsync("cold-dispatch", b);
        await pump.StartAsync(PumpService);
        await f.AssertBodyAsync(pump, b, "b", 0, pending, ticket, continuation);
        await pump.StopAsync();
        AssertConfirmed(await f.ReadAsync(setup, b), pending, ticket);
        await f.CompleteAsync(setup, b, 1);
        await f.AssertReleasedAsync(setup, b, [ticket]);
        AssertBody(f.Work.For(b), pending);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private static readonly ResourcePoolName Pool = ResourcePoolName.Create("promotion-recovery");
        private static readonly WorkflowEventContract<string> Report =
            WorkflowEventContract<string>.Create(EventName.Create("release-protection"), EventContractVersion.Initial);
        private static readonly ResourceGovernancePartitionId Partition = ResourceGovernancePartitionId.Create("p05");
        private readonly Func<IServiceCollection> provider;
        private readonly Type providerType;
        private readonly Func<DbConnection> connect;
        private readonly string schema;
        private readonly bool sqlServer;
        private readonly CancellationTokenSource deadline =
            CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        private readonly List<Root> roots = [];
        private readonly Clock clock = new(DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        private readonly DurableWorkflowDefinition<Input, State> definition;
        internal WorkRecorder Work { get; } = new();
        internal CancellationToken Token => deadline.Token;

        internal Fixture(Func<IServiceCollection> provider, Type providerType,
            Func<DbConnection> connect, string schema, bool sqlServer)
        {
            this.provider = provider;
            this.providerType = providerType;
            this.connect = connect;
            this.schema = schema;
            this.sqlServer = sqlServer;
            deadline.CancelAfter(TimeSpan.FromSeconds(75));
            definition = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
                .Init<Input>(input => new State(input.Key, 0, input.Iterations))
                .CompleteWithin(TimeSpan.FromHours(2))
                .While(state => state.Value.Iteration < state.Value.Iterations, iteration => iteration
                    .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(Pool)), lease => lease
                        .Then<ProtectedStep>()
                        .Wait(Report, state => CorrelationId.Create(state.Value.Correlation), TimeSpan.FromHours(1))
                        .Then<Advance>()))
                .End(state => state.Value).Build();
        }

        internal async Task<Root> RootAsync(string name, InstanceId? target = null, bool holdBefore = false, bool holdAfter = false)
        {
            var services = provider();
            var log = new RootLog(name);
            services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Information).AddProvider(log));
            services.AddSingleton(Work);
            services.AddTransient<ProtectedStep>();
            services.AddTransient<Advance>();
            services.AddSingleton<IDurableResourceLeaseCertificationGate>(log);
            services.AddSingleton<TimeProvider>(clock.TimeProvider);
            Decorate<IWorkflowEventStore>(services, port => EventProbe.Create(port, log, target, holdBefore, holdAfter));
            Decorate<IWorkflowOutboxStore>(services, port => new OutboxProbe(port, log));
            services.Remove(Assert.Single(services, row => row.ServiceType == typeof(IWorkflowInboxStore)));
            services.AddSingleton<IWorkflowInboxStore>(root => (EventProbe)root.GetRequiredService<IWorkflowEventStore>());
            services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
                ResourcePools = new()
                {
                    PartitionId = Partition,
                    Pools = [DurableResourcePoolDefinition.Create(Pool, 1, TimeSpan.FromHours(1))]
                }
            }).AddWorkflow(definition);
            var root = new Root(services.BuildServiceProvider(), log, Token);
            roots.Add(root);
            await root.StartAsync(null, providerType.Assembly);
            var native = root.Probe.Native.GetType();
            Assert.Equal(providerType.Assembly, native.Assembly);
            root.Log.Write("provider-bound", new { provider = native.FullName });
            return root;
        }

        internal async Task<InstanceId> StartAsync(Root root, string key, int iterations) =>
            (await Handle(root).StartOrGetAsync(new Input(key, iterations), StartIdempotencyKey.Create(key),
                Token)).GetHandleOrThrow().InstanceId;

        internal async Task DriveToWaitAsync(Root root, InstanceId instance)
        {
            var handle = await Handle(root).GetInstanceAsync(instance, Token);
            for (var i = 0; i < 32; i++)
            {
                if ((await handle.GetSnapshotAsync(Token)).ActiveWaits.Count == 1) return;
                await root.Runtime.DriveAsync(instance, Token);
            }
            Assert.Fail("The workflow must park at its business wait.");
        }

        internal async Task DriveToQueuedAsync(Root root, InstanceId instance)
        {
            for (var i = 0; i < 32; i++)
            {
                if ((await PoolAsync(root)).QueuedWaiters.Any(row => row.HolderInstanceId.Equals(instance)))
                {
                    _ = RequirePending(await ReadAsync(root, instance));
                    return;
                }
                await root.Runtime.DriveAsync(instance, Token);
            }
            _ = await ReadAsync(root, instance);
            Assert.Fail("The native queue and committed resource wait must both exist.");
        }

        internal async Task DrainSetupAsync(Root root)
        {
            var pump = root.Services.GetRequiredService<DurableContinuationPump>();
            for (var i = 0; i < 50; i++)
                if (await pump.PumpOnceAsync(Claim(), Token) == 0) return;
            Assert.Fail("Setup Continue records did not drain.");
        }

        internal async Task RequireNoContinueAsync(Root root)
        {
            var rows = await root.Outbox.Inner.ClaimAsync(Claim(), Token);
            foreach (var row in rows)
                Assert.True(await root.Outbox.Inner.ReleaseAsync(row.OutboxRecordId, row.DispatchAttempt, Token));
            Assert.Empty(rows);
            root.Log.Write("no-eligible-continue", new { count = rows.Count });
        }

        internal async Task ResizeAsync(Root root, int capacity)
        {
            Assert.IsType<DurableResourcePoolResizeResult.Applied>(
                await root.Services.GetRequiredService<IDurableResourcePoolManagement>().ResizeAsync(Pool, capacity,
                    ResourcePoolOperationId.Create($"resize-{capacity}"), Token));
            root.Log.Write("promotion-applied", new { capacity });
        }

        internal async Task ReportAsync(Root root, InstanceId instance)
        {
            var handle = await Handle(root).GetInstanceAsync(instance, Token);
            var wait = Assert.Single((await handle.GetSnapshotAsync(Token)).ActiveWaits);
            Assert.IsType<WorkflowEventAcceptanceResult.Accepted>(
                await root.Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(WorkflowInboundEvent<string>.Create(
                    Report, EventId.Create($"report-{wait.CorrelationId.Value}"), wait.CorrelationId, null, clock.Now,
                    new WorkflowEventRoute.Direct(instance), "finished"), Token));
            var inbox = root.Services.GetRequiredService<DurableInboxContinuationPump>();
            var applied = await inbox.PumpOnceAsync(100, Token);
            var item = await root.Services.GetRequiredService<IWorkflowInboxStore>().GetByEventIdAsync(EventId.Create($"report-{wait.CorrelationId.Value}"), Token);
            root.Log.Write("report-handoff", new { applied, item = item.Value });
            Assert.Equal(InboxRecordState.Applied, item.Value.State);
        }

        internal async Task CompleteAsync(Root root, InstanceId instance, int iterations)
        {
            await ReportAsync(root, instance);
            var handle = await Handle(root).GetInstanceAsync(instance, Token);
            for (var i = 0; i < 32 && (await handle.GetSnapshotAsync(Token)).Status != WorkflowInstanceStatus.Completed; i++)
                await root.Runtime.DriveAsync(instance, Token);
            _ = await ReadAsync(root, instance);
            var output = Assert.IsType<WorkflowOutputResult<State>.Available>(await handle.GetOutputAsync(Token)).Output;
            Assert.Equal(iterations, output.Iteration);
        }

        internal async Task<ResourcePoolSnapshot> PoolAsync(Root root) =>
            (await root.Services.GetRequiredService<IResourcePoolStore>().GetPoolAsync(Pool.Value, Token)).Value;

        internal async Task<Observation> ReadAsync(Root root, InstanceId instance)
        {
            var checkpoint = (await root.Probe.Native.LoadCheckpointAsync(instance, Token)).Value;
            var history = await root.Probe.Native.LoadTailAsync(new WorkflowStreamId(instance), StreamVersion.Empty, Token);
            var head = await root.Services.GetRequiredService<IDurableResourceGovernanceStore>().LoadLatestAsync(Partition, Token);
            var pool = await PoolAsync(root);
            var governance = head.Record!.Payload.ToArray();
            root.Log.Write("native-observation", new
            {
                instance, W = checkpoint.StreamVersion.Value, checkpoint.Payload, G = head.Version, governance,
                checkpointSha256 = Convert.ToHexStringLower(SHA256.HashData(checkpoint.Payload)),
                governanceSha256 = Convert.ToHexStringLower(SHA256.HashData(governance)),
                history = history.Select(row => JsonSerializer.SerializeToElement(row, row.GetType())), pool
            });
            return new Observation(checkpoint, history, head.Version, governance, pool);
        }

        internal async Task<NativeOutbox> ReadNativeOutboxAsync(Root root)
        {
            await using var connection = connect();
            var frame = await ProviderNativeFaultCertification.FrameAsync(connection, schema, sqlServer, Token);
            var key = sqlServer ? "doc:workflow:outbox" : "orcacore_outbox";
            Assert.True(frame.TryGetValue(key, out var rows), $"Missing native {key}.");
            var selected = new SortedDictionary<string, string[]>(StringComparer.Ordinal) { [key] = rows };
            root.Log.Write("native-outbox", new { digest = ProviderNativeFaultCertification.Digest(selected), rows });
            return new NativeOutbox(sqlServer, rows);
        }

        internal async Task AssertCommittedAsync(Root root, InstanceId instance, ProviderCommitBatch batch, OutboxWrite continuation,
            StreamVersion version, int acquisitions)
        {
            var read = await ReadAsync(root, instance);
            Assert.Equal(version, read.W);
            Assert.Equal(batch.Checkpoint!.Payload, read.Checkpoint.Payload);
            Assert.Equal(acquisitions, read.Acquired.Length);
            Assert.Equal(Assert.Single(batch.Events.OfType<WorkflowResourcePoolAcquiredEvent>()).EventId, read.Acquired[^1].EventId);
            (await ReadNativeOutboxAsync(root)).RequirePending(continuation);
        }

        internal async Task AssertBodyAsync(Root root, InstanceId instance, string key, int iteration, Pending pending,
            ResourcePoolTicket ticket, OutboxWrite continuation)
        {
            await root.Outbox.Dispatched(continuation.OutboxRecordId).WaitAsync(Token);
            var claim = Assert.Single(root.Outbox.Claims, row => row.OutboxRecordId == continuation.OutboxRecordId);
            Assert.Equal(continuation.Payload, claim.Payload);
            Assert.True(claim.DispatchAttempt > 0);
            var work = Work.For(instance).Where(row => row.Iteration == iteration).ToArray();
            AssertBody(work, pending);
            Assert.Contains(root.Log.Confirmed, row => row.Fact.InstanceId.Equals(instance) &&
                row.Fact.ObligationId == pending.Owner.ObligationId && row.Sequence < work[0].Sequence &&
                root.Outbox.ClaimSequences[continuation.OutboxRecordId] < row.Sequence &&
                row.Fact.LeaseProtectionToken.Value == pending.Owner.ProtectionToken &&
                row.Fact.Tickets.Any(held => held.TicketId == ticket.TicketId.ToString("N") &&
                    held.ProviderGeneration == ticket.ProviderGeneration));
            var handle = await Handle(root).GetInstanceAsync(instance, Token);
            Assert.Equal(CorrelationId.Create($"{key}-{iteration}"),
                Assert.Single((await handle.GetSnapshotAsync(Token)).ActiveWaits).CorrelationId);
        }

        internal async Task AssertReleasedAsync(Root root, InstanceId instance, ResourcePoolTicket[] tickets)
        {
            var read = await ReadAsync(root, instance);
            Assert.Equal(tickets, read.Acquired.SelectMany(row => row.Tickets));
            Assert.Equal(tickets, read.History.OfType<WorkflowResourcePoolReleasedEvent>().SelectMany(row => row.Tickets));
            Assert.DoesNotContain(read.Pool.HeldTickets, row => row.HolderInstanceId.Equals(instance));
            Assert.DoesNotContain(read.Pool.QueuedWaiters, row => row.HolderInstanceId.Equals(instance));
            Assert.Equal(WorkflowInstanceStatus.Completed, read.Checkpoint.Status);
        }

        private DurableDefinitionHandle<Input, State> Handle(Root root) =>
            root.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);

        public async ValueTask DisposeAsync()
        {
            Work.Release.TrySetResult();
            foreach (var root in roots) root.Release();
            var failures = new List<Exception>();
            for (var i = roots.Count - 1; i >= 0; i--)
            {
                try { await roots[i].DisposeAsync(); }
                catch (Exception failure) { failures.Add(failure); }
            }
            deadline.Dispose();
            if (failures.Count != 0) throw new AggregateException("P05 host cleanup failed.", failures);
        }
    }

    private sealed record NativeOutbox(bool SqlServer, string[] Rows)
    {
        private IEnumerable<JsonElement> ReadRows() => Rows.Select(row => JsonSerializer.Deserialize<JsonElement>(row));

        internal void RequirePending(OutboxWrite expected)
        {
            var row = Assert.Single(ReadRows(), row =>
                ProviderNativeFaultFrameAssertions.Outbox(row, SqlServer).OutboxRecordId == expected.OutboxRecordId);
            var actual = ProviderNativeFaultFrameAssertions.Outbox(row, SqlServer);
            Assert.Equal(expected.Kind, actual.Kind);
            Assert.Equal(expected.Payload, actual.Payload);
            Assert.Equal(0, actual.DispatchAttempt);
            ProviderNativeFaultFrameAssertions.AssertPending(row, SqlServer);
        }

        internal void RequireAbsent(OutboxRecordId forbidden) =>
            Assert.DoesNotContain(ReadRows(), row => ProviderNativeFaultFrameAssertions.Outbox(row, SqlServer).OutboxRecordId == forbidden);
    }

    private static Pending RequirePending(Observation read)
    {
        var instance = read.Checkpoint.InstanceId;
        var waiter = Assert.Single(read.Pool.QueuedWaiters, row => row.HolderInstanceId.Equals(instance));
        var envelope = DurableExecutionEnvelopeV2.Deserialize(read.Checkpoint.Payload);
        var lease = Assert.Single(envelope.OwnedObligations, row => row.HolderKey == waiter.HolderKey);
        var wait = Assert.Single(read.Checkpoint.RuntimeState.ActiveWaits, row => row.WaitId.Equals(WaitId.Parse(lease.ObligationId)));
        var owner = new DurableResourceLeaseOwner(instance, checked((int)envelope.ContinueAsNewGeneration),
            lease.ObligationId, lease.FiberId, lease.ScopeId ?? "root", lease.HolderKey!, lease.ProtectionToken!);
        Assert.Equal(WorkflowInstanceStatus.Waiting, read.Checkpoint.Status);
        Assert.Equal(lease.LeaseRequirements, waiter.Requirements);
        Assert.Equal(lease.RegistrationSequence, wait.WaitSequence);
        Assert.Equal(owner.FiberOccurrence, wait.FiberId?.Value);
        Assert.Equal(owner.ScopeOccurrence, wait.ScopeId?.Value ?? "root");
        Write("queued-occurrence", new { owner, wait, lease.LeaseRequirements, W = read.W.Value, read.G });
        return new Pending(owner, wait, lease.LeaseRequirements);
    }

    private static void AssertPromotion(Observation before, Observation after, Pending pending, ResourcePoolTicket ticket)
    {
        Assert.Equal(before.W, after.W);
        Assert.Equal(before.Checkpoint.Payload, after.Checkpoint.Payload);
        Assert.Equal(before.Checkpoint.RuntimeState.ActiveWaits, after.Checkpoint.RuntimeState.ActiveWaits);
        Assert.Equal(before.History.Select(row => row.EventId), after.History.Select(row => row.EventId));
        Assert.True(after.G > before.G);
        Assert.DoesNotContain(after.Pool.QueuedWaiters, row => row.HolderKey == pending.Owner.HolderKey);
        Assert.Equal(pending.Owner.HolderKey, ticket.HolderKey);
        Assert.Equal(pending.Owner.InstanceId, ticket.HolderInstanceId);
        Assert.Equal(pending.Owner.FiberOccurrence, ticket.FiberId?.Value);
        Assert.Equal(pending.Owner.ScopeOccurrence, ticket.ScopeId?.Value ?? "root");

        using var governance = JsonDocument.Parse(after.Governance);
        var state = governance.RootElement.GetProperty("State");
        var proof = Assert.Single(state.GetProperty("ReservationProvenance").EnumerateArray(),
            row => row.GetProperty("ObligationId").GetString() == pending.Owner.ObligationId);
        AssertOwner(proof, pending.Owner);
        Assert.Equal(before.W.Value, proof.GetProperty("WorkflowVersion").GetInt64());
        Assert.Equal(after.G, proof.GetProperty("GovernanceVersion").GetInt64());
        Assert.Equal(pending.Requirements.Select(row => (row.PoolName, row.Count)), proof.GetProperty("Requirements").EnumerateArray()
            .Select(row => (row.GetProperty("PoolName").GetString()!, row.GetProperty("Units").GetInt32())));
        AssertStoredTicket(Assert.Single(proof.GetProperty("Tickets").EnumerateArray()), ticket);
    }

    private static void AssertOwner(JsonElement proof, DurableResourceLeaseOwner expected)
    {
        Assert.Equal(expected.InstanceId.ToString(), proof.GetProperty("InstanceId").GetString());
        Assert.Equal(expected.Generation, proof.GetProperty("Generation").GetInt32());
        Assert.Equal(expected.ObligationId, proof.GetProperty("ObligationId").GetString());
        Assert.Equal(expected.HolderKey, proof.GetProperty("HolderKey").GetString());
        Assert.Equal(expected.ProtectionToken, proof.GetProperty("ProtectionToken").GetString());
        Assert.Equal(expected.FiberOccurrence, proof.GetProperty("FiberOccurrence").GetString());
        Assert.Equal(expected.ScopeOccurrence, proof.GetProperty("ScopeOccurrence").GetString());
    }

    private static void AssertStoredTicket(JsonElement saved, ResourcePoolTicket ticket)
    {
        Assert.Equal(ticket.TicketId.ToString("N"), saved.GetProperty("TicketId").GetString());
        Assert.Equal(ticket.PoolName, saved.GetProperty("PoolName").GetString());
        Assert.Equal(ticket.Count, saved.GetProperty("Units").GetInt32());
        Assert.Equal(ticket.ProviderGeneration, saved.GetProperty("ProviderGeneration").GetInt64());
        Assert.Equal(ticket.AcquiredAt, saved.GetProperty("AcquiredAt").GetDateTimeOffset());
        Assert.Equal(ticket.ExpiresAt, saved.GetProperty("ExpiresAt").ValueKind == JsonValueKind.Null
            ? (DateTimeOffset?)null : saved.GetProperty("ExpiresAt").GetDateTimeOffset());
        Assert.Equal(ticket.HolderInstanceId.ToString(), saved.GetProperty("InstanceId").GetString());
        Assert.Equal(ticket.HolderKey, saved.GetProperty("HolderKey").GetString());
    }

    private static void AssertConfirmed(Observation read, Pending pending, ResourcePoolTicket ticket)
    {
        using var governance = JsonDocument.Parse(read.Governance);
        var proof = Assert.Single(governance.RootElement.GetProperty("State").GetProperty("OwnershipConfirmations").EnumerateArray(),
            row => row.GetProperty("ObligationId").GetString() == pending.Owner.ObligationId);
        AssertOwner(proof, pending.Owner);
        AssertStoredTicket(Assert.Single(proof.GetProperty("Tickets").EnumerateArray()), ticket);
    }

    private static OutboxWrite AssertCandidate(ProviderCommitBatch batch, StreamVersion expected, Pending pending, ResourcePoolTicket ticket)
    {
        Assert.Equal(expected, batch.ExpectedVersion);
        var acquired = Assert.Single(batch.Events.OfType<WorkflowResourcePoolAcquiredEvent>());
        Assert.Equal(pending.Owner.HolderKey, acquired.HolderKey);
        Assert.Equal(pending.Owner.InstanceId, acquired.InstanceId);
        Assert.Equal(ticket, Assert.Single(acquired.Tickets));
        var checkpoint = Assert.IsType<CheckpointWrite>(batch.Checkpoint);
        Assert.DoesNotContain(checkpoint.RuntimeState.ActiveWaits, wait => wait.WaitId.Equals(pending.Wait.WaitId));
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
        var lease = Assert.Single(envelope.OwnedObligations, row => row.ObligationId == pending.Owner.ObligationId);
        Assert.Equal(pending.Wait.WaitSequence, lease.RegistrationSequence);
        Assert.Equal(pending.Requirements, lease.LeaseRequirements);
        Assert.Equal(pending.Owner.ProtectionToken, lease.ProtectionToken);
        var continuation = Assert.Single(batch.OutboxRecords, row => row.Kind == OutboxKinds.Continue);
        Assert.Equal(pending.Owner.InstanceId, DurableContinuationSignal.Deserialize(continuation.Payload).InstanceId);
        Assert.Equal(0, continuation.DispatchAttempt);
        return continuation;
    }

    private static void AssertBody(BodyWitness[] work, Pending pending)
    {
        Assert.Equal(new[] { "enter", "return" }, work.Select(row => row.Phase));
        Assert.All(work, row =>
        {
            Assert.Equal(pending.Owner.ProtectionToken, row.Token);
        });
    }

    private static async Task<ProviderCommitBatch> RequireProposalAsync(Root root, Task completed, string assertion, CancellationToken token)
    {
        var first = await Task.WhenAny(root.Probe.Proposed.Task, completed).WaitAsync(token);
        Assert.True(first == root.Probe.Proposed.Task, $"{assertion}: the {root.Log.Name} pass completed without an acquisition proposal.");
        return await root.Probe.Proposed.Task;
    }

    private static ResourcePoolTicket Ticket(ResourcePoolSnapshot pool, InstanceId instance) =>
        Assert.Single(pool.HeldTickets, row => row.HolderInstanceId.Equals(instance));

    private static OutboxClaimRequest Claim() =>
        new(100, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1))
        {
            KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue)
        };

    private sealed record Pending(DurableResourceLeaseOwner Owner, CheckpointActiveWait Wait,
        IReadOnlyList<ResourcePoolRequirement> Requirements);

    private sealed record Observation(CheckpointWrite Checkpoint, IReadOnlyList<WorkflowEvent> History, long G,
        byte[] Governance, ResourcePoolSnapshot Pool)
    {
        internal StreamVersion W => Checkpoint.StreamVersion;
        internal WorkflowResourcePoolAcquiredEvent[] Acquired => History.OfType<WorkflowResourcePoolAcquiredEvent>().ToArray();
    }

    public sealed record Input(string Key, int Iterations);
    public sealed record State(string Key, int Iteration, int Iterations)
    {
        public string Correlation => $"{Key}-{Iteration}";
    }

    private sealed record BodyWitness(InstanceId Instance, int Iteration, string Phase, string Token, long Sequence);

    private sealed class WorkRecorder
    {
        private readonly ConcurrentQueue<BodyWitness> work = new();
        internal bool HoldB1 { get; set; }
        internal TaskCompletionSource Entered { get; } = Signal();
        internal TaskCompletionSource Release { get; } = Signal();
        internal BodyWitness[] For(InstanceId instance) => work.Where(row => row.Instance.Equals(instance)).ToArray();

        internal void Record(BodyWitness witness)
        {
            work.Enqueue(witness);
            Write("protected-step", witness);
        }
    }

    private sealed class ProtectedStep(WorkRecorder recorder) : IStep<State>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken cancellationToken)
        {
            Assert.NotNull(context.ResourceLease);
            var witness = new BodyWitness(context.Execution.WorkflowInstanceId, context.State.Iteration, "enter",
                context.ResourceLease.ProtectionToken.Value, NextSequence());
            recorder.Record(witness);
            if (recorder.HoldB1 && context.State is { Key: "b", Iteration: 0 })
            {
                recorder.Entered.TrySetResult();
                await recorder.Release.Task.WaitAsync(cancellationToken);
            }
            recorder.Record(witness with { Phase = "return", Sequence = NextSequence() });
            return new StepResult.Completed();
        }
    }

    private sealed class Advance : IStep<State>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken cancellationToken)
        {
            context.ReplaceState(context.State with { Iteration = context.State.Iteration + 1 });
            return ValueTask.FromResult<StepResult>(new StepResult.Completed());
        }
    }

    private static long sequence;
    private static long NextSequence() => Interlocked.Increment(ref sequence);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void Write(string phase, object data) =>
        TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new { phase, data }));

    private static void Decorate<T>(IServiceCollection services, Func<T, T> decorate) where T : class
    {
        var original = Assert.Single(services, row => row.ServiceType == typeof(T));
        Assert.NotNull(original.ImplementationFactory);
        services.Remove(original);
        services.AddSingleton<T>(provider => decorate((T)original.ImplementationFactory(provider)));
    }
}
