using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using Xunit;

namespace OrcaCore.ProviderCertification;

// A is an explicit xUnit worker. B is the test process, running its own engine and
// connection pool against the same fresh schema. No workflow state crosses IPC.
public static partial class OwnerProcessCertification
{
    public enum Cut
    {
        BeforeDispatch, AfterDispatch, BeforeSubmission, AfterSubmission,
        BeforeReceipt, AfterReceipt, BeforeResult, AfterResult,
        BeforePublication, AfterPublication, BeforeAcknowledgement, AfterAcknowledgement,
        BeforeControlAppend, AfterControlAppend, ExpiredBeforeEntry,
        SameVersion, LiveRollback, Killed, Paused, Forced, StaleAcknowledgement,
        BeforeParking, AfterParking, SameVersionBudgetExhausted, AfterOrdinaryCommit, AfterRateOnlyCommit,
        BeforeResourceReturn, AfterResourceReturn
    }

    private const string WorkerParameters = "ORCA_OWNER_PROCESS";
    private const string WorkerConnection = "ORCA_OWNER_CONNECTION";
    public static bool IsWorker => Environment.GetEnvironmentVariable(WorkerParameters) is not null;

    private sealed record Scenario(Cut Cut, string Schema, string Directory, Guid Definition)
    {
        internal string FileName(string name) => Path.Combine(Directory, name);
        internal bool ResourceReturn => Cut is Cut.BeforeResourceReturn or Cut.AfterResourceReturn;
        internal bool CommittedAdmission => Cut is Cut.AfterOrdinaryCommit or Cut.AfterRateOnlyCommit;
        internal bool Parking => Cut is Cut.BeforeParking or Cut.AfterParking;
        internal bool Protected => Cut is Cut.SameVersion or Cut.Forced;
        internal bool Control => Cut is Cut.LiveRollback or Cut.Killed or Cut.Paused or Cut.Forced
            or Cut.BeforeControlAppend or Cut.AfterControlAppend;
        internal bool Ack => Cut is Cut.BeforeAcknowledgement or Cut.AfterAcknowledgement or Cut.StaleAcknowledgement;
    }

    private sealed record Marker(int Pid, Guid Definition, Cut Cut, Guid Instance, Guid Claim, int Attempt);
    private sealed record Submission(int Pid, string Operation, int Attempt);

    private sealed class Host : IAsyncDisposable
    {
        private readonly ServiceProvider container;
        private readonly DurableWorkflowDefinition<string> definition;
        private readonly Scenario scenario;
        internal readonly DurableCommandProcessor Processor;
        internal readonly DurableWorkflowRuntime Runtime;
        internal readonly IWorkflowEventStore Events;
        internal readonly IInstanceAuthorityStore Authority;
        internal readonly IResourcePoolStore Pools;
        internal readonly IWorkflowOutboxStore Outbox;
        internal readonly Gate Gate;

        internal Host(IServiceCollection services, Scenario p, bool original, CancellationToken token,
            DurableDriverBudget? budget = null)
        {
            scenario = p;
            Gate = new(p, original, token);
            if (p.Parking) services.AddSingleton<Prime>();
            services.AddSingleton(new Body(p, Gate, original, token));
            services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
            {
                StructuredExecution = new StructuredExecutionHostOptions
                    { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
                ResourcePools = new DurableResourcePoolOptions
                {
                    PartitionId = ResourceGovernancePartitionId.Create("default"),
                    Pools = [DurableResourcePoolDefinition.Create(ResourcePoolName.Create("X"), 1, TimeSpan.FromHours(1))]
                }
            });
            container = services.BuildServiceProvider();
            Events = container.GetRequiredService<IWorkflowEventStore>();
            Authority = (IInstanceAuthorityStore)Events;
            Pools = container.GetRequiredService<IResourcePoolStore>();
            Outbox = container.GetRequiredService<IWorkflowOutboxStore>();
            if (p.ResourceReturn) AdvanceTo(ReturnTime);
            var probe = new Boundary(Events, Authority, Pools, Gate) { Inner = Events };
            var resource = ExecutionResourceName.Create("orders-db");
            var definitions = new DurableDefinitionRegistry(container)
            {
                ExecutionResources = p.ResourceReturn
                    ? ExecutionResourceCatalog.Create(c => c.For(resource).Distributed().MaxConcurrent(1))
                    : p.Parking || p.CommittedAdmission ? ExecutionResourceCatalog.Create(c =>
                {
                    var limit = c.For(resource).Distributed().MaxStarts(1, TimeSpan.FromMinutes(3));
                    if (p.Cut == Cut.AfterOrdinaryCommit) limit.MaxConcurrent(1);
                }) : ExecutionResourceCatalog.Empty
            };
            Processor = new DurableCommandProcessor(new DurableCommandRuntime(probe, Pools)
                { AuthorityPort = probe, ContinuationWake = p.ResourceReturn ? new DurableContinuationWake() : null })
                { Definitions = definitions, DeadlineClock = TimeProvider.System };
            Runtime = new DurableWorkflowRuntime(Processor, definitions, TimeProvider.System, budget,
                projectionStore: container.GetRequiredService<IWorkflowProjectionStore>());
            var root = Workflow.Durable<int>(DefinitionId.Parse(p.Definition.ToString()), DefinitionVersion.Initial)
                .Init<string>(_ => 0);
            definition = p.CommittedAdmission || p.ResourceReturn
                ? root.Then<Body>().UsingResource(resource).End().Build()
                : p.Parking
                ? root.Then<Prime>().UsingResource(resource).Then<Body>().UsingResource(resource)
                    .WithStepTimeout(TimeSpan.FromSeconds(20)).End().Build()
                : p.Protected
                ? root.AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(ResourcePoolName.Create("X"))),
                    lease => lease.Then<Body>()).End().Build()
                : p.Cut == Cut.ExpiredBeforeEntry
                    ? root.Then<Body>().WithStepTimeout(TimeSpan.FromMinutes(1)).End().Build()
                    : root.Then<Body>().End().Build();
            Runtime.RegisterDefinition(definition);
        }

        internal Task InitializeAsync(Type providerType, CancellationToken token) =>
            container.GetServices<IHostedService>().Single(s => s.GetType().Assembly == providerType.Assembly).StartAsync(token);

        internal void AdvanceTo(DateTimeOffset instant) =>
            ((IFencedTimerScheduler)Events).InstanceAuthorityClock.TestUtcNow = () => instant;

        internal ValueTask<InstanceAuthority> ReadAsync(InstanceId id, CancellationToken token) =>
            Authority.UpdateAuthorityAsync(id.Value, (row, _) => row, token);

        internal Task<IReadOnlyList<WorkflowEvent>> HistoryAsync(InstanceId id, CancellationToken token) =>
            Events.LoadTailAsync(new WorkflowStreamId(id), StreamVersion.Empty, token);

        internal async Task CancelAsync(InstanceId id, CancellationToken token)
        {
            var command = new CancelWorkflowCommand
                { CommandId = CommandId.New(), InstanceId = id, RequestedAt = await Authority.UtcNowAsync(token) };
            Assert.Equal(DurableCommandOutcome.Committed, (await Processor.ProcessAsync(command, token)).Outcome);
        }

        // Freeze both processes at the same instant. Only the controller
        // moves the recovery clock after the original process dies.
        internal static readonly DateTimeOffset ReturnTime = DateTimeOffset.UnixEpoch.AddYears(65);

        internal async Task<InstanceId> StartWaiterAsync(CancellationToken token)
        {
            var waiter = await Runtime.StartOrGetAsync<string, int>(scenario.Schema + "-waiter",
                definition.DefinitionId, definition.DefinitionVersion, "waiter", token);
            await Runtime.DriveAsync(waiter.InstanceId, DurableDriveMode.RequiredShared, token);
            return waiter.InstanceId;
        }

        internal async Task StartAsync(CancellationToken token)
        {
            var handle = await Runtime.StartOrGetAsync<string, int>(scenario.Schema,
                definition.DefinitionId, definition.DefinitionVersion, "start", token);
            if (scenario.Parking && !Gate.Stopped)
                await Runtime.DriveAsync(handle.InstanceId, DurableDriveMode.RequiredShared, token);
            if (scenario.Ack)
            {
                var pump = new DurableContinuationPump(new Acknowledgement(Outbox, Gate, handle.InstanceId), Runtime, Processor);
                await pump.PumpOnceAsync(Request(await Authority.UtcNowAsync(token)), token);
            }
            var drain = Processor.Runtime.DrainPhysicalAsync(token);
            if (scenario.Cut == Cut.Forced)
            {
                Assert.False(drain.IsCompleted);
                Write(scenario.FileName("draining"), Environment.ProcessId);
            }
            await drain;
        }

        public ValueTask DisposeAsync() => container.DisposeAsync();
    }

    private static OutboxClaimRequest Request(DateTimeOffset now) =>
        new(100, now, TimeSpan.FromMinutes(5)) { KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue) };

    private sealed class Prime : IStep<int>
    {
        public ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken cancellationToken) =>
            ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }

    private sealed class Body(Scenario scenario, Gate gate, bool original, CancellationToken deadline) : IStep<int>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken cancellationToken)
        {
            var id = context.Execution.WorkflowInstanceId;
            var submission = new Submission(Environment.ProcessId, context.Execution.OperationId.Value, context.Execution.AttemptNumber);
            if (scenario.ResourceReturn)
            {
                Write(scenario.FileName($"entry-{id.Value:N}-{submission.Pid}"), submission);
                if (original)
                {
                    Write(scenario.FileName("holding"), id.Value);
                    await WaitAsync(scenario.FileName("release"), deadline);
                }
                return new StepResult.Completed();
            }
            Write(scenario.FileName($"entry-{submission.Pid}"), submission);
            if (!original && scenario.Cut == Cut.SameVersion)
            {
                Write(scenario.FileName("successor"), submission);
                await WaitAsync(scenario.FileName("substitution-rejected"), deadline);
            }
            await gate.StopAsync(Cut.BeforeSubmission, id.Value);
            // The receiver is independent of the provider transaction. Count every
            // request, including replay, and apply one durable effect per operation.
            Write(scenario.FileName($"submit-{submission.Pid}"), submission);
            var effect = scenario.FileName("effect");
            if (File.Exists(effect))
                Assert.Equal(Read<Submission>(effect).Operation, submission.Operation);
            else Write(effect, submission);
            await gate.StopAsync(Cut.AfterSubmission, id.Value);
            if (original && scenario.Control)
            {
                using var registration = cancellationToken.Register(() => Write(scenario.FileName("signal"), submission));
                if (scenario.Cut is Cut.BeforeControlAppend or Cut.AfterControlAppend)
                    gate.InBody.TrySetResult(id);
                else await gate.StopAsync(scenario.Cut, id.Value);
                await WaitAsync(scenario.FileName("return"), deadline);
            }
            Write(scenario.FileName($"returned-{submission.Pid}"), submission);
            return new StepResult.Completed();
        }
    }

    private static void Write<T>(string path, T value)
    {
        File.WriteAllBytes(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(value));
        File.Move(path + ".tmp", path);
    }

    private static T Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllBytes(path))!;

    private static async Task WaitAsync(string path, CancellationToken token)
    {
        while (!File.Exists(path)) await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, token);
    }

    public static async Task WorkerAsync(Func<string, string, IServiceCollection> services)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var p = JsonSerializer.Deserialize<Scenario>(Environment.GetEnvironmentVariable(WorkerParameters)!)!;
        var connection = Environment.GetEnvironmentVariable(WorkerConnection)!;
        await using var host = new Host(services(connection, p.Schema), p, true, token);
        var start = host.StartAsync(token);
        if (p.Cut is Cut.BeforeControlAppend or Cut.AfterControlAppend)
        {
            var inBody = host.Gate.InBody.Task;
            if (await Task.WhenAny(start, inBody) == start) await start;
            await host.CancelAsync(await inBody.WaitAsync(token), token);
        }
        await start;
        Assert.True(host.Gate.Stopped, "The worker finished without observing its boundary.");
        if (p.Cut == Cut.SameVersion)
        {
            Write(p.FileName("resumed"), true);
            var prior = Assert.IsType<PhysicalDispatch>(host.Gate.Dispatch);
            await WaitAsync(p.FileName("successor"), token);
            var successor = await host.Authority.UpdateAuthorityAsync(prior.Grant.Instance, (row, now) =>
            {
                var later = Assert.Single(row.Activity.Values, a => a.Dispatch.Id != prior.Id);
                Assert.NotEqual(prior.Grant.Boot, later.Dispatch.Grant.Boot);
                Assert.Null(later.Returned);
                Assert.False(row.RecordReturn(prior with { Id = later.Dispatch.Id }, now));
                Assert.False(row.RecordReturn(later.Dispatch with { Grant = prior.Grant }, now));
                Assert.True(row.RecordReturn(prior, now));
                Assert.Equal(later, row.Activity[later.Dispatch.Id]);
                return later.Dispatch.Id;
            }, token);
            Write(p.FileName("substitution-rejected"), successor);
        }
        if (p.Cut is Cut.LiveRollback or Cut.Forced or Cut.Paused)
        {
            var dispatch = Assert.IsType<PhysicalDispatch>(host.Gate.Dispatch);
            await WaitAsync(p.FileName("duplicate"), token);
            await VerifyReturnAsync(host.Authority, dispatch, token);
        }
        Write(p.FileName("finished"), Environment.ProcessId);
    }

    private static async Task VerifyReturnAsync(IInstanceAuthorityStore authority, PhysicalDispatch original, CancellationToken token)
    {
        await authority.UpdateAuthorityAsync(original.Grant.Instance, (row, now) =>
        {
            var receipt = row.Activity[original.Id];
            Assert.NotNull(receipt.Returned);
            Assert.True(row.Terminal);
            foreach (var forged in new[]
            {
                original with { Id = Guid.NewGuid() }, original with { Attempt = original.Attempt + 1 },
                original with { Operation = "substitution" }, original with { Generation = original.Generation + 1 },
                original with { Grant = original.Grant with { Store = Guid.NewGuid() } },
                original with { Grant = original.Grant with { Instance = Guid.NewGuid() } },
                original with { Grant = original.Grant with { Boot = Guid.NewGuid() } },
                original with { Grant = original.Grant with { Epoch = row.Epoch } }
            })
                Assert.False(row.RecordReturn(forged, now));
            Assert.True(row.RecordReturn(original, now));
            Assert.Equal(receipt, row.Activity[original.Id]);
            return true;
        }, token);
    }
}
