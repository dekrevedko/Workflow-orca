using System.Security.Cryptography;
using System.Text.Json;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrcaCore;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Providers.SqlServer;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using EventId = OrcaCore.EventId;

if (args[0] == "inspect-pe")
{
    // Separate metadata measurement: read package PE tables, without loading
    // product assemblies or trusting the journey's reflection observation.
    var files = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(args[1]))!;
    var values = files.OrderBy(p => p.Key, StringComparer.Ordinal).Select(pair =>
    {
        using var stream = File.OpenRead(pair.Value);
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        return new { Name = pair.Key, Sha256 = Check.Hash(File.ReadAllBytes(pair.Value)),
            Mvid = metadata.GetGuid(metadata.GetModuleDefinition().Mvid).ToString() };
    }).ToArray();
    File.WriteAllText(args[2], JsonSerializer.Serialize(new { Pid = Environment.ProcessId, Assemblies = values }));
    return;
}

var role = args[0];
var provider = args[1];
var manifest = Path.GetFullPath(args[2]);
var output = Path.GetFullPath(args[3]);
var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllBytes(manifest))!;
Check.That(settings.Role == role && settings.Provider == provider, "immutable role/provider manifest");
Check.That(!File.Exists(output), "fresh role receipt");
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
var journey = new Journey(settings, deadline.Token);
var result = await journey.RunAsync();
var assemblies = AppDomain.CurrentDomain.GetAssemblies()
    .Where(a => a.GetName().Name!.StartsWith("OrcaCore", StringComparison.Ordinal))
    .Select(a => new { Name = a.GetName().Name!, Path = a.Location,
        Sha256 = Check.Hash(File.ReadAllBytes(a.Location)), Mvid = a.ManifestModule.ModuleVersionId.ToString() })
    .OrderBy(a => a.Name, StringComparer.Ordinal).ToArray();
File.WriteAllText(output, JsonSerializer.Serialize(new
{
    SchemaVersion = 1, Role = role, Provider = provider, Pid = Environment.ProcessId,
    settings.RunId, settings.Nonce, settings.DatabaseRoute, settings.Partition,
    ManifestSha256 = Check.Hash(File.ReadAllBytes(manifest)), settings.PriorReceiptSha256,
    HostStarted = journey.Started, HostStopped = journey.Stopped, HostDisposed = journey.Disposed,
    Result = result, Assemblies = assemblies
}, new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"R08 {provider} {role} passed in PID {Environment.ProcessId}.");

public sealed record Settings(string RunId, string Nonce, string Role, string Provider,
    string DatabaseRoute, string Partition, string Correlation, string Confirmation,
    string Shrink, string Restore, string GrantEvent, string? PriorReceiptSha256 = null,
    SeedProof? Seed = null, OperateProof? Operate = null);
public sealed record Input(string Correlation);
public sealed record Arm(int Value);
public sealed record Done(int Value);
public sealed class State { public string Correlation { get; set; } = ""; public int Result { get; set; } }
public sealed record TicketProof(string TicketId, string Pool, int Units, long ProviderGeneration,
    DateTimeOffset ReviewDeadline, bool ReviewMarked);
public sealed record LeaseProof(string ObligationId, string InstanceId, string DefinitionId,
    int DefinitionVersion, int Generation, string Fiber, string Scope, string AuthoredLocation,
    string ProtectionToken, string Status, TicketProof[] Tickets, DateTimeOffset? QuarantinedAt,
    string? AcceptedConfirmationId);
public sealed record PoolProof(string Name, int Capacity, int Reserved, int Debt, int Queued,
    DateTimeOffset? OldestReviewDeadline);
public sealed record TaskProof(string InstanceId, string ProtectionToken, string OperationId,
    int Attempt, int TaskId, int Entries, int Returns, bool ExactRegisteredTaskJoined,
    string Status);
public sealed record WaitProof(string WaitId, long Sequence, string EventName, string Correlation,
    string? Fiber, string? Scope);
public sealed record JournalProof(int MatchedIndex, int ConsumedIndex, int AcquiredIndex,
    string GrantEventId, string MatchedJournalEventId, string ConsumedJournalEventId,
    string AcquiredJournalEventId, string ConsumedCommand, string AcquiredCommand,
    WaitProof Wait, string Holder, TicketProof[] Tickets);
public sealed record SeedProof(LeaseProof OriginalA, LeaseProof A, LeaseProof B, PoolProof[] Pools,
    TaskProof AuthorTask, int BodyBEntries, string TerminationStatus);
public sealed record ResizeProof(string OperationId, string Pool, int Capacity, PoolProof Snapshot);
public sealed record OperateProof(LeaseProof DiscoveredA, WaitProof Wait, ResizeProof Shrink,
    ResizeProof Restore, ResizeProof Replay, string Conflict, string ConfirmationStatus, LeaseProof PendingB, LeaseProof HeldB,
    LeaseProof ReleasedA, TaskProof BodyTask, JournalProof Journal, string Acceptance,
    Done Output, PoolProof[] Drained);

public sealed class Journey(Settings settings, CancellationToken token)
{
    internal static readonly ResourcePoolName X = ResourcePoolName.Create("r08-x");
    internal static readonly ResourcePoolName Y = ResourcePoolName.Create("r08-y");
    internal static readonly WorkflowEventContract<Arm> ArmContract = WorkflowEventContract<Arm>.Create(
        EventName.Create("R08-arm"), EventContractVersion.Initial);
    private readonly BodyGate a = new();
    private readonly BodyGate b = new();
    private readonly List<Task> owned = [];
    private IHost host = null!;
    private IDurableResourceLeaseDiagnostics leases = null!;
    private IDurableResourcePoolManagement pools = null!;
    private IDurableResourceLeaseRecovery recovery = null!;
    private IWorkflowEventStore events = null!;
    private DurableWorkflowDefinition<Input, Done> definitionA = null!;
    private DurableWorkflowDefinition<Input, Done> definitionB = null!;
    public bool Started { get; private set; }
    public bool Stopped { get; private set; }
    public bool Disposed { get; private set; }

    public async Task<object> RunAsync()
    {
        var connection = Environment.GetEnvironmentVariable("ORCACORE_R08_CONNECTION")
            ?? throw new InvalidOperationException("Connection required in environment");
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        if (settings.Provider == "PostgreSQL") builder.Services.AddOrcaCorePostgreSqlDurableProvider(new(connection, "public"));
        else if (settings.Provider == "SQLServer") builder.Services.AddOrcaCoreSqlServerDurableProvider(new(connection, "r08"));
        else throw new InvalidOperationException("Unknown provider");
        definitionA = Workflow.Durable<State>(DefinitionId.Parse("4e0e0647-739a-44f7-87dc-4220166cbd41"), DefinitionVersion.Initial)
            .Init<Input>(i => new State { Correlation = i.Correlation })
            .Wait(ArmContract, s => CorrelationId.Create(s.Value.Correlation), TimeSpan.FromHours(1))
            .AcquireResources(Request(), scope => scope.Then<StepA>())
            .End(s => new Done(s.Value.Result)).Build();
        definitionB = Workflow.Durable<State>(DefinitionId.Parse("fe161a01-17ac-43ec-a92f-1de93ea65e64"), DefinitionVersion.Initial)
            .Init<Input>(i => new State { Correlation = i.Correlation })
            .AcquireResources(Request(), scope => scope.Then<StepB>())
            .End(s => new Done(s.Value.Result)).Build();
        builder.Services.AddSingleton(new StepA(a)); builder.Services.AddSingleton(new StepB(b));
        builder.Services.AddOrcaCoreEventReader(WorkflowEventContract.Create(
            EventName.Create("ResourcePoolGranted"), EventContractVersion.Initial));
        builder.Services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new StructuredExecutionHostOptions
                { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new DurableResourcePoolOptions
            {
                PartitionId = ResourceGovernancePartitionId.Create(settings.Partition),
                Pools = [DurableResourcePoolDefinition.Create(X, 1, TimeSpan.FromHours(1)),
                    DurableResourcePoolDefinition.Create(Y, 2, TimeSpan.FromHours(1))]
            }
        }).AddWorkflow(definitionA).AddWorkflow(definitionB);
        host = builder.Build();
        Exception? operationFailure = null;
        try
        {
            // The seed initializes the real database. Cold CLI roots deliberately do
            // not start progression loops before the explicit reservation/wake cut.
            if (settings.Role == "seed") await StartHost();
            leases = host.Services.GetRequiredService<IDurableResourceLeaseDiagnostics>();
            pools = host.Services.GetRequiredService<IDurableResourcePoolManagement>();
            recovery = host.Services.GetRequiredService<IDurableResourceLeaseRecovery>();
            events = host.Services.GetRequiredService<IWorkflowEventStore>();
            _ = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definitionA.Reference);
            _ = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definitionB.Reference);
            return settings.Role switch
            {
                "seed" => await Seed(), "operate" => await Operate(), "verify" => await Verify(),
                _ => throw new InvalidOperationException("Unknown role")
            };
        }
        catch (Exception error) { operationFailure = error; throw; }
        finally
        {
            // No receipt is emitted until the actual returned body tasks, all owned
            // ingress calls and host teardown have completed successfully.
            a.Release(); b.Release();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var failures = new List<Exception>();
            async Task Attempt(Func<Task> action)
            {
                try { await action(); } catch (Exception error) { failures.Add(error); }
            }
            await Attempt(() => a.JoinIfRegistered(cleanup.Token));
            await Attempt(() => b.JoinIfRegistered(cleanup.Token));
            foreach (var call in owned) await Attempt(() => call.WaitAsync(cleanup.Token));
            if (Started) await Attempt(async () => { await host.StopAsync(cleanup.Token); Stopped = true; });
            await Attempt(async () =>
            {
                if (host is IAsyncDisposable asyncHost) await asyncHost.DisposeAsync(); else host.Dispose();
                Disposed = true;
            });
            if (failures.Count > 0)
            {
                if (operationFailure is not null) failures.Insert(0, operationFailure);
                throw new AggregateException("R08 owned work/host cleanup failed", failures);
            }
        }
    }

    private async Task StartHost() { await host.StartAsync(token); Started = true; }
    private static ResourceLeaseRequest Request() => ResourceLeaseRequest.Create(
        ResourceLeaseRequirement.Require(X), ResourceLeaseRequirement.Require(Y, 2));
    private async Task<LeaseProof> Lease(string protection) => View(await leases.GetAsync(LeaseProtectionToken.Parse(protection), token)
        ?? throw new InvalidOperationException("Missing lease"));
    private async Task<LeaseProof> Find(string instance, string status)
    {
        var rows = new List<LeaseProof>();
        await foreach (var row in leases.EnumerateOutstandingAsync(token)) rows.Add(View(row));
        var match = rows.Single(l => l.InstanceId == instance && l.Status == status);
        Check.Same(match, await Lease(match.ProtectionToken), "enumeration and Get agree");
        return match;
    }
    private async Task<PoolProof[]> Pools() => (await pools.ListAsync(token)).Select(View)
        .OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
    private async Task<SeedProof> Seed()
    {
        var registry = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>();
        var ha = registry.GetRequiredHandle(definitionA.Reference);
        var hb = registry.GetRequiredHandle(definitionB.Reference);
        var startA = ha.StartOrGetAsync(new Input(settings.Correlation), StartIdempotencyKey.Create(settings.RunId + "-A"), token).AsTask();
        owned.Add(startA); var instanceA = (await startA).GetHandleOrThrow();
        Check.That((await instanceA.GetSnapshotAsync(token)).Status == WorkflowInstanceStatus.Waiting && a.Entries == 0,
            "A starts parked before physical admission");
        var arm = WorkflowInboundEvent<Arm>.Create(ArmContract, EventId.Create(settings.RunId + "-arm"),
            CorrelationId.Create(settings.Correlation), null, DateTimeOffset.UtcNow,
            new WorkflowEventRoute.Direct(instanceA.InstanceId), new Arm(1));
        var delivery = host.Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(arm, token).AsTask();
        owned.Add(delivery); await a.Entered.Task.WaitAsync(token);
        Check.That(a.Instance == instanceA.InstanceId.ToString(), "actual A task owns the started handle");
        var original = await Find(a.Instance, "Held"); Check.Group(original); Check.Definition(original, true);
        Check.That(original.Tickets.All(t => t.ProviderGeneration == 1), "fresh partition's first per-pool ticket generations");
        var startB = hb.StartOrGetAsync(new Input(settings.Correlation + "-B"), StartIdempotencyKey.Create(settings.RunId + "-B"), token).AsTask();
        owned.Add(startB); var instanceB = (await startB).GetHandleOrThrow();
        LeaseProof? queued = null;
        await Check.Until(async () =>
        {
            var rows = new List<DurableResourceLeaseObligationSnapshot>();
            await foreach (var l in leases.EnumerateOutstandingAsync(token)) rows.Add(l);
            var row = rows.SingleOrDefault(l => l.InstanceId.Equals(instanceB.InstanceId));
            queued = row is null ? null : View(row); return queued?.Status == "Queued";
        }, token);
        Check.Definition(queued!, false);
        Check.That(queued!.Tickets.Length == 0 && b.Entries == 0 && !a.Task!.IsCompleted, "live A blocks empty B");
        var terminate = instanceA.TerminateAsync(token).AsTask(); owned.Add(terminate);
        var terminated = await terminate;
        Check.That(terminated == WorkflowTerminationStatus.Terminated && !a.Task!.IsCompleted, "terminal metadata precedes physical return");
        var q = await Find(original.InstanceId, "Quarantined"); Check.OwnerGroup(original, q);
        Check.That(q.QuarantinedAt is not null && q.AcceptedConfirmationId is null, "first quarantine time exists");
        a.Release(); await a.JoinIfRegistered(token);
        Check.That(await delivery is WorkflowEventAcceptanceResult.Accepted, "A arm accepted and owned delivery joined");
        var finalA = await Find(original.InstanceId, "Quarantined"); Check.Same(q, finalA, "physical return alone does not release quarantine");
        var finalB = await Find(instanceB.InstanceId.ToString(), "Queued");
        Check.That(finalB.Tickets.Length == 0 && b.Entries == 0, "B never enters before confirmation");
        var snapshots = await Pools(); Check.HeldPools(snapshots, 2, 0, 1);
        return new(original, finalA, finalB, snapshots, a.Proof(), b.Entries, terminated.ToString());
    }

    private async Task<OperateProof> Operate()
    {
        var seed = settings.Seed ?? throw new InvalidOperationException("Verified seed prerequisite required");
        var discovered = await Find(seed.A.InstanceId, "Quarantined"); Check.Same(seed.A, discovered, "cold discovery of full A group");
        Check.That(a.Entries == 0 && b.Entries == 0, "fresh CLI has no executing bodies");
        var beforeB = await Find(seed.B.InstanceId, "Queued"); Check.Same(seed.B, beforeB, "cold B remains queued");
        var bid = InstanceId.Parse(seed.B.InstanceId);
        var checkpoint = (await events.LoadCheckpointAsync(bid, token)).Value;
        var wait = checkpoint.RuntimeState.ActiveWaits.Single();
        var waitProof = new WaitProof(wait.WaitId.ToString(), wait.WaitSequence, wait.EventName, wait.CorrelationId.ToString(),
            wait.FiberId?.ToString(), wait.ScopeId?.ToString());
        Check.That(waitProof.EventName == "ResourcePoolGranted", "actual persisted resource wait");
        var shrink = await pools.ResizeAsync(Y, 1, ResourcePoolOperationId.Create(settings.Shrink), token)
            as DurableResourcePoolResizeResult.Applied ?? throw new InvalidOperationException("Shrink not applied");
        Check.HeldPools(await Pools(), 1, 1, 1); Check.OwnerGroup(discovered, await Lease(discovered.ProtectionToken));
        var restore = await pools.ResizeAsync(Y, 2, ResourcePoolOperationId.Create(settings.Restore), token)
            as DurableResourcePoolResizeResult.Applied ?? throw new InvalidOperationException("Restore not applied");
        Check.That(shrink.OperationId.Equals(ResourcePoolOperationId.Create(settings.Shrink)) && shrink.Pool.Equals(Y) && shrink.Capacity == 1 &&
            restore.OperationId.Equals(ResourcePoolOperationId.Create(settings.Restore)) && restore.Pool.Equals(Y) && restore.Capacity == 2,
            "independent full Applied operation/pool/capacity binding");
        Check.HeldPools(await Pools(), 2, 0, 1);
        var replay = await pools.ResizeAsync(Y, 1, ResourcePoolOperationId.Create(settings.Shrink), token);
        Check.Same(shrink, replay, "full original Applied including deadline");
        var conflict = await pools.ResizeAsync(X, 1, ResourcePoolOperationId.Create(settings.Shrink), token);
        Check.That(conflict is DurableResourcePoolResizeResult.Conflict c && c.OperationId.Equals(shrink.OperationId) &&
            c.RecordedPool.Equals(Y) && c.RecordedCapacity == 1 && c.AttemptedPool.Equals(X) && c.AttemptedCapacity == 1,
            "exact recorded and attempted intent");
        Check.HeldPools(await Pools(), 2, 0, 1); Check.Same(discovered, await Lease(discovered.ProtectionToken), "management preserves quarantine");
        var confirmed = await recovery.ConfirmProtectedWorkStoppedAsync(LeaseProtectionToken.Parse(discovered.ProtectionToken),
            StopConfirmationId.Create(settings.Confirmation), token);
        Check.That(confirmed == ProtectedWorkStopConfirmationStatus.Released, "physical prerequisite confirmed once");
        var pending = await Find(seed.B.InstanceId, "PendingCommit"); Check.Group(pending);
        Check.Definition(pending, false);
        Check.That(pending.Tickets.All(t => discovered.Tickets.All(a => a.TicketId != t.TicketId)) && b.Entries == 0,
            "fresh promoted reservation before any grant or body");
        Check.That(pending.Tickets.All(t => t.ProviderGeneration == discovered.Tickets.Single(a => a.Pool == t.Pool).ProviderGeneration + 1),
            "fresh second reservation advances each exact pool generation once");
        var afterConfirm = (await events.LoadCheckpointAsync(bid, token)).Value;
        Check.That(afterConfirm.StreamVersion.Equals(checkpoint.StreamVersion) && afterConfirm.RuntimeState.ActiveWaits.Single().WaitId.Equals(wait.WaitId),
            "confirmation itself does not deliver grant");
        var bh = await host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definitionB.Reference).GetInstanceAsync(bid, token);
        var inbound = WorkflowInboundEvent.Create(WorkflowEventContract.Create(EventName.Create(wait.EventName), EventContractVersion.Initial),
            EventId.Create(settings.GrantEvent), wait.CorrelationId, null, DateTimeOffset.UtcNow,
            new WorkflowEventRoute.Correlation(definitionB.DefinitionId));
        var delivery = host.Services.GetRequiredService<IWorkflowEventIngress>().AcceptAsync(inbound, token).AsTask();
        owned.Add(delivery); await b.Entered.Task.WaitAsync(token);
        Check.That(b.Instance == seed.B.InstanceId && b.Protection == pending.ProtectionToken, "B task owns promoted occurrence");
        var held = await Find(seed.B.InstanceId, "Held"); Check.OwnerGroup(pending, held);
        var facts = await events.LoadTailAsync(new WorkflowStreamId(bid), checkpoint.StreamVersion, token);
        var matched = facts.OfType<WorkflowWaitMatchedEvent>().Single();
        var consumed = facts.OfType<WorkflowResumeConsumedEvent>().Single();
        var acquired = facts.OfType<WorkflowResourcePoolAcquiredEvent>().Single();
        Check.That(matched.MatchedEventId.Equals(EventId.Create(settings.GrantEvent)) && matched.WaitId.Equals(wait.WaitId) &&
            matched.WaitSequence == wait.WaitSequence && matched.EventName == wait.EventName && Equals(matched.CorrelationId, wait.CorrelationId) &&
            Equals(matched.FiberId, wait.FiberId) && Equals(matched.ScopeId, wait.ScopeId), "grant matches exact persisted wait");
        Check.That(consumed.WaitId.Equals(wait.WaitId) && Equals(consumed.FiberId, wait.FiberId) && Equals(consumed.ScopeId, wait.ScopeId) &&
            consumed.CommandId.Equals(acquired.CommandId), "consumed resume owns acquired command");
        var ordered = facts.ToList(); var mi = ordered.IndexOf(matched); var ci = ordered.IndexOf(consumed); var ai = ordered.IndexOf(acquired);
        Check.That(mi >= 0 && ci > mi && ai > ci, "actual journal ordering");
        var ticketProofs = acquired.Tickets.Select(View).OrderBy(t => t.Pool, StringComparer.Ordinal).ToArray();
        Check.Same(pending.Tickets, ticketProofs, "journal uses exact promoted tickets");
        var liveCheckpoint = (await events.LoadCheckpointAsync(bid, token)).Value;
        Check.Same(ticketProofs, liveCheckpoint.RuntimeState.ActiveResourceTickets.Select(View).OrderBy(t => t.Pool, StringComparer.Ordinal).ToArray(), "checkpoint holds complete same group");
        var released = await Lease(discovered.ProtectionToken); Check.OwnerGroup(discovered, released);
        Check.That(released.Status == "Released" && released.QuarantinedAt is null && released.AcceptedConfirmationId == settings.Confirmation, "A tombstone retains receipt with status-scoped quarantine time");
        await foreach (var l in leases.EnumerateOutstandingAsync(token)) Check.That(l.ProtectionToken.ToString() != discovered.ProtectionToken, "A absent from outstanding");
        // Causality is established before hosted progression is allowed to finish
        // subsequent ordinary segments. No redrive is used to win the grant cut.
        await StartHost(); b.Release(); await b.JoinIfRegistered(token);
        var acceptance = await delivery; Check.That(acceptance is WorkflowEventAcceptanceResult.Accepted, "B public grant accepted");
        var completed = await bh.WaitForOutputAsync(token); Check.That(completed.Value == 42, "B actual successful typed output");
        Check.That(a.Entries == 0, "A never reenters in operator process");
        PoolProof[] drained = [];
        await Check.Until(async () => { drained = await Pools(); return drained.All(p => p.Reserved == 0 && p.Queued == 0 && p.Debt == 0); }, token);
        return new(discovered, waitProof, View(shrink), View(restore),
            View((DurableResourcePoolResizeResult.Applied)replay), Check.Json(conflict), confirmed.ToString(), pending, held, released, b.Proof(),
            new(mi, ci, ai, settings.GrantEvent, matched.EventId.ToString(), consumed.EventId.ToString(), acquired.EventId.ToString(),
                consumed.CommandId.ToString(), acquired.CommandId.ToString(), waitProof, acquired.HolderKey, ticketProofs),
            acceptance.GetType().Name, completed, drained);
    }

    private async Task<object> Verify()
    {
        var seed = settings.Seed ?? throw new InvalidOperationException("Seed required");
        var operated = settings.Operate ?? throw new InvalidOperationException("Operator required");
        var beforeA = await Lease(seed.A.ProtectionToken); Check.Same(operated.ReleasedA, beforeA, "cold original A tombstone");
        var before = await Pools(); Check.Same(operated.Drained, before, "cold drained pools");
        await foreach (var l in leases.EnumerateOutstandingAsync(token)) Check.That(l.ProtectionToken.ToString() != seed.A.ProtectionToken, "cold no A outstanding");
        var same = await recovery.ConfirmProtectedWorkStoppedAsync(LeaseProtectionToken.Parse(seed.A.ProtectionToken), StopConfirmationId.Create(settings.Confirmation), token);
        var unused = await recovery.ConfirmProtectedWorkStoppedAsync(LeaseProtectionToken.Parse(seed.A.ProtectionToken), StopConfirmationId.Create(settings.RunId + "-unused"), token);
        var conflict = await recovery.ConfirmProtectedWorkStoppedAsync(LeaseProtectionToken.Parse(seed.B.ProtectionToken), StopConfirmationId.Create(settings.Confirmation), token);
        Check.That(same == ProtectedWorkStopConfirmationStatus.AlreadyConfirmed && unused == same && conflict == ProtectedWorkStopConfirmationStatus.ConfirmationConflict,
            "cold idempotence and bound-ID precedence on physically settled B");
        Check.Same(beforeA, await Lease(seed.A.ProtectionToken), "replays preserve full tombstone");
        Check.Same(before, await Pools(), "replays/conflict preserve drained pools");
        Check.That(a.Entries == 0 && b.Entries == 0, "cold verifier runs no bodies");
        return new { A = beforeA, Pools = before, Same = same.ToString(), Unused = unused.ToString(), Conflict = conflict.ToString(), BodyEntries = 0 };
    }

    private static LeaseProof View(DurableResourceLeaseObligationSnapshot l) => new(l.ObligationId, l.InstanceId.ToString(),
        l.DefinitionId.ToString(), l.DefinitionVersion.Value, l.Generation, l.FiberOccurrence, l.ScopeOccurrence, l.AuthoredLocation.Value,
        l.ProtectionToken.ToString(), l.Status.ToString(), l.Tickets.Select(t => new TicketProof(Guid.Parse(t.TicketId).ToString("N"), t.Pool.Value, t.Units,
            t.ProviderGeneration, t.ReviewDeadline, t.ReviewMarked)).OrderBy(t => t.Pool, StringComparer.Ordinal).ToArray(),
        l.QuarantinedAt, l.AcceptedConfirmationId?.ToString());
    private static TicketProof View(ResourcePoolTicket t) => new(t.TicketId.ToString("N"), t.PoolName, t.Count, t.ProviderGeneration,
        t.ReviewDeadline ?? throw new InvalidOperationException("Missing governed deadline"), t.ReviewMarked);
    private static PoolProof View(DurableResourcePoolSnapshot p) => new(p.Name.Value, p.ConfiguredCapacity, p.ReservedUnits,
        p.ResizeDebt, p.QueuedRequestCount, p.OldestReviewDeadline);
    private static ResizeProof View(DurableResourcePoolResizeResult.Applied value) => new(value.OperationId.ToString(), value.Pool.Value, value.Capacity, View(value.Snapshot));
}

public sealed class StepA(BodyGate gate) : IStep<State>
{ public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token) => gate.Execute(context); }
public sealed class StepB(BodyGate gate) : IStep<State>
{ public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token) => gate.Execute(context); }
public sealed class BodyGate
{
    private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<StepResult>? Task { get; private set; }
    private Task<StepResult>? joinedTask;
    public int Entries; public int Returns;
    public string Instance { get; private set; } = "";
    public string Protection { get; private set; } = "";
    private string operation = ""; private int attempt;
    public ValueTask<StepResult> Execute(StepContext<State> context)
    {
        Check.That(Task is null, "one actual task per controlled body");
        Instance = context.Execution.WorkflowInstanceId.ToString(); Protection = context.ResourceLease!.ProtectionToken.ToString();
        operation = context.Execution.OperationId.ToString(); attempt = context.Execution.AttemptNumber;
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actual = Body(context, start.Task); Task = actual; start.SetResult();
        return new ValueTask<StepResult>(actual);
    }
    private async Task<StepResult> Body(StepContext<State> context, Task start)
    {
        await start; Interlocked.Increment(ref Entries); Entered.SetResult();
        // This controlled body owns all of its work and deliberately ignores the
        // engine cancellation token so terminal metadata cannot fake physical return.
        await release.Task; context.State.Result = 42; Interlocked.Increment(ref Returns);
        return new StepResult.Completed();
    }
    public void Release() => release.TrySetResult();
    public async Task JoinIfRegistered(CancellationToken token)
    {
        var actual = Task;
        if (actual is not null) { await actual.WaitAsync(token); joinedTask = actual; }
    }
    public TaskProof Proof()
    {
        var joined = ReferenceEquals(joinedTask, Task) && Task is not null;
        Check.That(joined && Task is { IsCompletedSuccessfully: true } && Entries == 1 && Returns == 1 && attempt == 1, "exact returned task physically joined");
        return new(Instance, Protection, operation, attempt, Task!.Id, Entries, Returns, joined, Task.Status.ToString());
    }
}
public static class Check
{
    public static void That(bool value, string message) { if (!value) throw new InvalidOperationException("R08: " + message); }
    public static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    public static string Json(object value) => JsonSerializer.Serialize(value, value.GetType());
    public static void Same(object a, object b, string message) => That(Json(a) == Json(b), message + "; expected=" + Json(a) + "; actual=" + Json(b));
    public static async Task Until(Func<Task<bool>> test, CancellationToken token) { while (!await test()) await Task.Delay(25, token); }
    public static void Group(LeaseProof l) => That(l.Tickets.Length == 2 && l.Tickets[0].Pool == "r08-x" && l.Tickets[0].Units == 1 &&
        l.Tickets[1].Pool == "r08-y" && l.Tickets[1].Units == 2 && l.Tickets.All(t => t.ProviderGeneration > 0), "complete X1/Y2 group");
    public static void Definition(LeaseProof l, bool first) => That(l.DefinitionId == (first ? "4e0e0647-739a-44f7-87dc-4220166cbd41" : "fe161a01-17ac-43ec-a92f-1de93ea65e64") &&
        l.DefinitionVersion == 1 && l.Generation == 0, "registered definition/version and initial workflow generation");
    public static void OwnerGroup(LeaseProof a, LeaseProof b) => Same(
        a with { Status = "", QuarantinedAt = null, AcceptedConfirmationId = null },
        b with { Status = "", QuarantinedAt = null, AcceptedConfirmationId = null }, "immutable occurrence and original ticket group");
    public static void HeldPools(PoolProof[] ps, int capacityY, int debtY, int queue) => That(ps.Length == 2 &&
        ps[0].Name == "r08-x" && ps[0].Capacity == 1 && ps[0].Reserved == 1 && ps[0].Debt == 0 && ps[0].Queued == queue &&
        ps[1].Name == "r08-y" && ps[1].Capacity == capacityY && ps[1].Reserved == 2 && ps[1].Debt == debtY && ps[1].Queued == queue,
        "held reservations, debt and queue accounting");
}
