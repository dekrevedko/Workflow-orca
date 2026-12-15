using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using OrcaCore;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Durable.Hosting;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Providers.PostgreSql;
using OrcaCore.Runtime.Protocol.ResourceGovernance;

Require(args is [] or ["--local-alerts"], "Unexpected drill arguments.");
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
var ct = deadline.Token;
var server = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ORCA_PILOT_POSTGRES"));
Require(server.Host == "127.0.0.1" && server.Database == "postgres", "Expected the isolated local server.");
await using var admin = NpgsqlDataSource.Create(server.ConnectionString);
var passwords = new[] { "worker", "ingress", "observer", "operator_role", "backup_role", "restore_role" }
    .ToDictionary(x => x, _ => Password());
foreach (var (name, password) in passwords)
    await Execute($"create role {name} login password '{password}'");
await Execute("""
    revoke create on schema public from public;
    revoke all on database postgres from public;
    grant connect on database postgres to worker, ingress, observer, operator_role, backup_role;
    create schema drill authorization worker;
    create schema restricted;
    create schema monitoring;
    create table monitoring.audit (instance_id uuid, action text, approved boolean, recorded timestamptz default now());
    grant usage on schema monitoring to operator_role, observer;
    grant insert on monitoring.audit to operator_role;
    grant select on monitoring.audit to observer;
    """);
await Execute("create database recovery owner restore_role");
await Execute("revoke all on database recovery from public");
await using var restore = NpgsqlDataSource.Create(Connection("restore_role", "recovery"));
await using (var create = restore.CreateCommand("create schema recovery_fixture"))
    await create.ExecuteNonQueryAsync(ct);

var pool = ResourcePoolName.Create("operator-pool");
var release = WorkflowEventContract<int>.Create(EventName.Create("ops.release"), EventContractVersion.Initial);
var publish = WorkflowEventContract<int>.Create(EventName.Create("ops.publish"), EventContractVersion.Initial);
var definition = Workflow.Durable<State>(DefinitionId.New(), DefinitionVersion.Initial)
    .Init<int>(id => new State(id, ""))
    .CompleteWithin(TimeSpan.FromMinutes(3))
    .AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(pool)), lease =>
        lease.Then<Hold>().Wait(release, state => Correlation(state.Value.Id)))
    .Publish(publish, state => Correlation(state.Value.Id), state => state.Value.Id)
    .End(state => state.Value.Id).Build();
var services = new ServiceCollection();
services.AddLogging();
services.AddTransient<Hold>();
var dispatcher = new RejectDelivery();
services.AddSingleton<IWorkflowEventDispatcher>(dispatcher);
services.AddSingleton<IMessageDispatcher, AcknowledgeLifecycle>();
services.AddOrcaCorePostgreSqlDurableProvider(new PostgreSqlDurableProviderOptions(Connection("worker"), "drill"));
services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
{
    StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
    ResourcePools = new()
    {
        PartitionId = ResourceGovernancePartitionId.Create("ops"),
        Pools = [DurableResourcePoolDefinition.Create(pool, 1, TimeSpan.FromMinutes(10))]
    }
}).AddWorkflow(definition);
await using var host = services.BuildServiceProvider();
var started = new Stack<IHostedService>();
try
{
    foreach (var service in host.GetServices<IHostedService>())
    {
        await service.StartAsync(ct);
        started.Push(service);
    }
    await Execute("""
        grant usage on schema drill to observer, ingress, backup_role;
        grant select on all tables in schema drill to backup_role;
        grant select on all sequences in schema drill to backup_role;
        grant select (outbox_record_id, instance_id, kind, dispatch_attempt, state, poison_code, poison_detail)
            on drill.orcacore_outbox to observer;
        grant select, insert on drill.orcacore_inbox to ingress;
        grant select, insert, update on drill.orcacore_inbox_routes to ingress;
        grant select on drill.orcacore_instance_projections, drill.orcacore_active_wait_projections to ingress;
        grant usage on sequence drill.orcacore_inbox_delivery_sequence to ingress;
        """);
    await using var observer = NpgsqlDataSource.Create(Connection("observer"));
    await using var op = NpgsqlDataSource.Create(Connection("operator_role"));
    await using var backup = NpgsqlDataSource.Create(Connection("backup_role"));
    await using (var count = backup.CreateCommand("select count(*) from drill.orcacore_outbox"))
        Require((long)(await count.ExecuteScalarAsync(ct))! == 0, "Expected a fresh backup source.");
    passwords["ingress"] = Password();
    await Execute($"alter role ingress password '{passwords["ingress"]}'");
    await using var input = new ServiceCollection()
        .AddOrcaCorePostgreSqlDurableProvider(new PostgreSqlDurableProviderOptions(Connection("ingress"), "drill"))
        .AddOrcaCoreDurableEventIngress().BuildServiceProvider();
    await using (var roles = admin.CreateCommand("""
        select count(*) from pg_roles where rolname in ('worker','operator_role','observer','ingress','backup_role','restore_role')
          and not (rolsuper or rolcreatedb or rolcreaterole or rolreplication or rolbypassrls)
          and not has_schema_privilege(rolname,'restricted','USAGE')
          and not has_database_privilege(rolname,case when rolname='restore_role' then 'postgres' else 'recovery' end,'CONNECT')
        """))
        Require((long)(await roles.ExecuteScalarAsync(ct))! == 6, "Identity escaped the database or schema boundary.");
    await using (var privileges = admin.CreateCommand("""
        select not has_table_privilege('observer','drill.orcacore_outbox','UPDATE')
           and not has_column_privilege('observer','drill.orcacore_outbox','payload','SELECT')
           and not has_table_privilege('backup_role','drill.orcacore_outbox','DELETE')
           and not has_table_privilege('ingress','drill.orcacore_outbox','TRUNCATE,UPDATE,INSERT,DELETE')
           and not has_table_privilege('ingress','drill.orcacore_checkpoints','UPDATE')
           and not has_schema_privilege('ingress','drill','CREATE')
        """))
        Require((bool)(await privileges.ExecuteScalarAsync(ct))!, "Unexpected operator permissions.");
    Record("roles", new { bounded = 6, rotated = "ingress", restoreTarget = "recovery" });

    var registry = host.GetRequiredService<IWorkflowDefinitionRegistry>().GetRequiredHandle(definition.Reference);
    var leases = host.GetRequiredService<IDurableResourceLeaseDiagnostics>();
    var pools = host.GetRequiredService<IDurableResourcePoolManagement>();
    var recovery = host.GetRequiredService<IDurableResourceLeaseRecovery>();
    var operations = host.GetRequiredService<IWorkflowOperationalStore>();
    await using var monitor = args.Contains("--local-alerts") ? new LocalMonitor(leases, operations, ct) : null;
    if (monitor is not null) await monitor.WaitFor(0);
    var original = (await registry.StartOrGetAsync(1, StartIdempotencyKey.Create("owner"), ct)).GetHandleOrThrow();
    await Until(async () => (await original.GetSnapshotAsync(ct)).ActiveWaits.Any(x => x.EventContract.Equals(release)));
    var key = LeaseProtectionToken.Parse((await original.GetStateAsync<State>(ct)).Token);
    var held = await leases.GetAsync(key, ct) ?? throw new InvalidOperationException("Missing held ticket.");
    var next = (await registry.StartOrGetAsync(2, StartIdempotencyKey.Create("next"), ct)).GetHandleOrThrow();
    await Until(async () => (await pools.GetAsync(pool, ct)).QueuedRequestCount == 1);
    await using var listener = await observer.OpenConnectionAsync(ct);
    var alerts = new List<string>();
    listener.Notification += (_, e) => alerts.Add(e.Payload);
    await using (var listen = new NpgsqlCommand("listen rc1_drill", listener))
        await listen.ExecuteNonQueryAsync(ct);

    // Only an authenticated operator with the explicitly confirmed instance may invoke termination.
    async Task<bool> Terminate(NpgsqlDataSource identity, Guid? confirmed)
    {
        await using var verify = identity.CreateCommand("select current_user = 'operator_role'");
        var authorized = (bool)(await verify.ExecuteScalarAsync(ct))! && confirmed == original.InstanceId.Value;
        await using var audit = op.CreateCommand("insert into monitoring.audit(instance_id, action, approved) values ($1,'terminate',$2)");
        audit.Parameters.AddWithValue(original.InstanceId.Value);
        audit.Parameters.AddWithValue(authorized);
        await audit.ExecuteNonQueryAsync(ct);
        if (!authorized) return false;
        return await original.TerminateAsync(ct) == WorkflowTerminationStatus.Terminated;
    }
    Require(!await Terminate(observer, original.InstanceId.Value) && !await Terminate(op, null) &&
        !await Terminate(op, next.InstanceId.Value) && await Terminate(op, original.InstanceId.Value),
        "Destructive confirmation policy failed.");
    await using (var audit = observer.CreateCommand("select count(*)=4 and count(*) filter (where approved)=1 from monitoring.audit"))
        Require((bool)(await audit.ExecuteScalarAsync(ct))!, "Incomplete audit.");
    Record("termination", new { instance = original.InstanceId.Value, denied = 3, approved = 1, audited = 4 });
    var quarantine = await leases.GetAsync(key, ct);
    Require(quarantine is { Status: DurableResourceLeaseObligationStatus.Quarantined } &&
        (await pools.GetAsync(pool, ct)) is { ReservedUnits: 1, QueuedRequestCount: 1 }, "Quarantine lost capacity.");
    if (monitor is not null) await monitor.WaitFor(1);
    await Notify("quarantined", quarantine!.Tickets.Sum(ticket => ticket.Units));

    var proof = StopConfirmationId.Create("operator-stop-1");
    Require(!Hold.Stopped(key) && (await pools.GetAsync(pool, ct)).ReservedUnits == 1, "Missing live work.");
    await Hold.StopAsync(key);
    Require(Hold.Stopped(key) && await recovery.ConfirmProtectedWorkStoppedAsync(key, proof, ct) == ProtectedWorkStopConfirmationStatus.Released &&
        await recovery.ConfirmProtectedWorkStoppedAsync(key, proof, ct) == ProtectedWorkStopConfirmationStatus.AlreadyConfirmed, "Stop proof failed.");
    await Until(async () => (await next.GetSnapshotAsync(ct)).ActiveWaits.Any(x => x.EventContract.Equals(release)));
    var successor = LeaseProtectionToken.Parse((await next.GetStateAsync<State>(ct)).Token);
    var granted = await leases.GetAsync(successor, ct);
    Require(granted is { Status: DurableResourceLeaseObligationStatus.Held } &&
        granted.Tickets.Single().TicketId != held.Tickets.Single().TicketId && !key.Equals(successor), "Successor reused obligation.");
    if (monitor is not null) await monitor.WaitFor(2);
    Record("recovery", new { queued = 1, reserved = 1, released = 1, replay = "AlreadyConfirmed", distinctTicket = true });

    var envelope = WorkflowInboundEvent<int>.Create(release, EventId.Create("operator-release"), Correlation(2),
        null, DateTimeOffset.UtcNow, new WorkflowEventRoute.Direct(next.InstanceId), 2);
    var ingress = input.GetRequiredService<IWorkflowEventIngress>();
    Require(await ingress.AcceptAsync(envelope, ct) is WorkflowEventAcceptanceResult.Accepted &&
        await ingress.AcceptAsync(envelope, ct) is WorkflowEventAcceptanceResult.Duplicate, "Rotated ingress failed.");
    Require(await next.WaitForOutputAsync(ct) == 2, "Successor output failed.");
    await Until(async () => (await operations.GetOperatorStatisticsAsync(ct)).Pressure.ExternalOutboxPoisonedCount == 1);
    var pressure = (await operations.GetOperatorStatisticsAsync(ct)).Pressure;
    if (monitor is not null) await monitor.WaitFor(3);
    await Notify("poisoned", pressure.ExternalOutboxPoisonedCount);
    Require(alerts.SequenceEqual(["quarantined:1", "poisoned:1"]), "Alert receipt mismatch.");
    await using var diagnostic = observer.CreateCommand("""
        select outbox_record_id, kind, dispatch_attempt, poison_code, poison_detail, instance_id
        from drill.orcacore_outbox where state = 'Poisoned'
        """);
    await using var row = await diagnostic.ExecuteReaderAsync(ct);
    Require(await row.ReadAsync(ct) && row.GetGuid(5) == next.InstanceId.Value && row.GetInt32(2) == 1 &&
        row.GetString(1) == "workflow-event" && row.GetString(3) == "OPERATOR_DRILL" && dispatcher.Events.Count == 1, "Poison identity mismatch.");
    Record("poison", new { record = row.GetGuid(0), lane = row.GetString(1), attempts = row.GetInt32(2),
        code = row.GetString(3), detail = !row.IsDBNull(4), eventId = dispatcher.Events.Single(), effects = 0, alerts });
    Require(!await row.ReadAsync(ct) && (await pools.GetAsync(pool, ct)) is { ReservedUnits: 0, QueuedRequestCount: 0 }, "Unexpected residue.");
    await foreach (var _ in leases.EnumerateOutstandingAsync(ct)) throw new InvalidOperationException("Unsettled obligation.");

    async Task Notify(string signal, long count)
    {
        await using var send = op.CreateCommand("select pg_notify('rc1_drill', $1)");
        send.Parameters.AddWithValue($"{signal}:{count}");
        await send.ExecuteNonQueryAsync(ct);
        await listener.WaitAsync(ct);
    }
}
finally
{
    Hold.Dispose();
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    foreach (var service in started) await service.StopAsync(stop.Token);
}
Console.WriteLine("OPERATOR PASS");

static string Password() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
string Connection(string role, string database = "postgres") => new NpgsqlConnectionStringBuilder(server.ConnectionString)
    { Database = database, Username = role, Password = passwords[role] }.ConnectionString;
static CorrelationId Correlation(int n) => CorrelationId.Create($"ops-{n}");
async Task Execute(string sql)
{
    await using var command = admin.CreateCommand(sql);
    await command.ExecuteNonQueryAsync(ct);
}
async Task Until(Func<Task<bool>> read)
{
    while (!await read()) await Task.Delay(100, ct);
}
static void Record(string stage, object observations) => Console.WriteLine(JsonSerializer.Serialize(new { stage, observations }));
static void Require(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
}

internal sealed record State(int Id, string Token);
internal sealed class Hold : IStep<State>
{
    // Simulated external executor, independent of workflow termination.
    private static readonly TaskCompletionSource Stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static readonly Task Executor = Task.Run(async () => await Stop.Task);
    private static LeaseProtectionToken? owner;
    public ValueTask<StepResult> ExecuteAsync(StepContext<State> context, CancellationToken token)
    {
        var key = context.ResourceLease!.ProtectionToken;
        if (context.State.Id == 1) owner = key;
        context.ReplaceState(context.State with { Token = key.Value });
        return ValueTask.FromResult<StepResult>(new StepResult.Completed());
    }
    internal static async Task StopAsync(LeaseProtectionToken key)
    {
        if (!key.Equals(owner)) throw new InvalidOperationException("Stop identity mismatch.");
        Stop.TrySetResult();
        await Executor;
    }
    internal static bool Stopped(LeaseProtectionToken key) => key.Equals(owner) && Executor.IsCompletedSuccessfully;
    internal static void Dispose() => Stop.TrySetResult();
}

internal sealed class RejectDelivery : IWorkflowEventDispatcher
{
    internal readonly System.Collections.Concurrent.ConcurrentQueue<string> Events = new();
    public ValueTask<WorkflowEventDispatchResult> DispatchAsync(WorkflowOutboundEvent envelope, CancellationToken token)
    {
        Events.Enqueue(envelope.EventId.Value);
        return ValueTask.FromResult<WorkflowEventDispatchResult>(
            new WorkflowEventDispatchResult.PermanentFailure(WorkflowEventDispatchFailure.Create("OPERATOR_DRILL")));
    }
}

internal sealed class AcknowledgeLifecycle : IMessageDispatcher
{
    public Task<DispatchResult> DispatchAsync(OutboxWrite record, CancellationToken token) =>
        Task.FromResult(record.Kind == "workflow-lifecycle-v1" ? DispatchResult.Success : DispatchResult.PermanentFailure);
}
