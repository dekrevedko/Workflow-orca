using System.Data.Common;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class ResourceSettlementProcessCertification
{
    private sealed record Parameters(string Nonce, string Definition, string RivalDefinition, string Directory, bool Expired);
    public sealed record Entry(string Kind, string Nonce, int Pid, string Instance, string Token, string Operation,
        int Ordinal, DateTimeOffset Deadline, string LeasePhase, long W);
    private sealed record QuarantineEntry(string Token, string? PriorPhase, long PriorW, DateTimeOffset At, EventId[] EventIds);
    private sealed record NativeCommit(long W, string? Path, WorkflowInstanceStatus? Status, QuarantineEntry[]? QuarantineEntries = null);
    private sealed record Marker(int WorkerPid, string Nonce, string Instance, string EngineHash, string CertificationHash);
    public static bool IsWorker => Environment.GetEnvironmentVariable("ORCA_R05_ROLE") is "seed" or "recover";
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch.AddYears(60);
    // Allow an actual 30-second reader window to expire while the step still
    // has one second to run in the unexpired schedule.
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    public sealed record JobState(string Key, string Phase, string Actor, int Effects, Entry Submission);

    // Append-only SQL invocation ledger. Unlike a (token,operation) job key it never hides a redispatch.
    public sealed class Ledger(Func<DbConnection> connection, string qualifiedTable)
    {
        public async Task AddAsync(Entry entry, CancellationToken ct)
        {
            await using var db = connection(); await db.OpenAsync(ct);
            await using var command = db.CreateCommand(); command.CommandText = $"insert into {qualifiedTable} (id,payload) values (@id,@payload)";
            var id = command.CreateParameter(); id.ParameterName = "@id"; id.Value = Guid.CreateVersion7().ToString(); command.Parameters.Add(id);
            var payload = command.CreateParameter(); payload.ParameterName = "@payload"; payload.Value = JsonSerializer.Serialize(entry); command.Parameters.Add(payload);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(ct));
        }
        private static string JobKey(Entry entry) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(entry.Nonce + "|" + entry.Token + "|" + entry.Operation)));
        private async Task<int> JobWriteAsync(string sql, Entry entry, string actor, CancellationToken ct)
        {
            await using var db = connection(); await db.OpenAsync(ct); await using var command = db.CreateCommand();
            command.CommandText = sql.Replace("{jobs}", qualifiedTable + "_jobs", StringComparison.Ordinal);
            foreach (var (name, value) in new[] { ("@key", JobKey(entry)), ("@actor", actor), ("@payload", JsonSerializer.Serialize(entry)) })
            { var parameter = command.CreateParameter(); parameter.ParameterName = name; parameter.Value = value; command.Parameters.Add(parameter); }
            return await command.ExecuteNonQueryAsync(ct);
        }
        public async Task<JobState> SubmitOrObserveAsync(Entry entry, CancellationToken ct)
        {
            var inserted = await JobWriteAsync("insert into {jobs} (job_key,phase,actor,effects,payload) select @key,'Submitted','',0,@payload where not exists (select 1 from {jobs} where job_key=@key)", entry, "", ct);
            Assert.InRange(inserted, 0, 1); return await ReadJobAsync(entry, ct);
        }
        public async Task<JobState> ReadJobAsync(Entry entry, CancellationToken ct)
        {
            await using var db = connection(); await db.OpenAsync(ct); await using var command = db.CreateCommand();
            command.CommandText = $"select job_key,phase,actor,effects,payload from {qualifiedTable}_jobs";
            await using var rows = await command.ExecuteReaderAsync(ct); Assert.True(await rows.ReadAsync(ct));
            var job = new JobState(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.GetInt32(3), JsonSerializer.Deserialize<Entry>(rows.GetString(4))!);
            Assert.False(await rows.ReadAsync(ct)); Assert.Equal(JobKey(entry), job.Key); return job;
        }
        public Task<int> ClaimJobAsync(Entry entry, string actor, CancellationToken ct) =>
            JobWriteAsync("update {jobs} set phase='Running',actor=@actor where job_key=@key and phase='Submitted' and actor=''", entry, actor, ct);
        public Task<int> EffectJobAsync(Entry entry, string actor, CancellationToken ct) =>
            JobWriteAsync("update {jobs} set effects=effects+1 where job_key=@key and phase='Running' and actor=@actor", entry, actor, ct);
        public Task<int> ReturnJobAsync(Entry entry, string actor, CancellationToken ct) =>
            JobWriteAsync("update {jobs} set phase='Returned' where job_key=@key and phase='Running' and actor=@actor", entry, actor, ct);
        public async Task<Entry[]> ReadAsync(CancellationToken ct)
        {
            await using var db = connection(); await db.OpenAsync(ct);
            await using var command = db.CreateCommand(); command.CommandText = $"select payload from {qualifiedTable} order by id";
            await using var rows = await command.ExecuteReaderAsync(ct); var result = new List<Entry>();
            while (await rows.ReadAsync(ct)) result.Add(JsonSerializer.Deserialize<Entry>(rows.GetString(0))!);
            return result.ToArray();
        }
    }

    private sealed class Body(Parameters p, Ledger ledger, IWorkflowEventStore events, string role) : IStep<int>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken cancellationToken)
        {
            var checkpoint = (await events.LoadCheckpointAsync(context.Execution.WorkflowInstanceId, cancellationToken)).Value;
            var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload);
            var lease = Assert.Single(envelope.OwnedObligations, row => row.ProtectionToken == context.ResourceLease!.ProtectionToken.Value);
            var fiber = Assert.Single(envelope.Fibers, row => row.AttemptInFlight);
            var entry = new Entry("physical-entry", p.Nonce, Environment.ProcessId, context.Execution.WorkflowInstanceId.ToString(),
                context.ResourceLease!.ProtectionToken.Value, context.Execution.OperationId.Value, context.Execution.AttemptNumber,
                fiber.TimeoutDeadline!.Value, lease.LeasePhase!, (await new DurableAggregateLoader(events).LoadAsync(context.Execution.WorkflowInstanceId, cancellationToken)).StreamVersion.Value);
            await File.WriteAllBytesAsync(Path.Combine(p.Directory, role + "-body-checkpoint.json"), JsonSerializer.SerializeToUtf8Bytes(checkpoint), cancellationToken);
            await File.WriteAllBytesAsync(Path.Combine(p.Directory, role + "-body-envelope.json"), checkpoint.Payload, cancellationToken);
            await ledger.AddAsync(entry, cancellationToken);
            var job = await ledger.SubmitOrObserveAsync(entry, cancellationToken);
            Assert.Equal((entry.Instance, entry.Token, entry.Operation, entry.Ordinal, entry.Deadline),
                (job.Submission.Instance, job.Submission.Token, job.Submission.Operation, job.Submission.Ordinal, job.Submission.Deadline));
            await ledger.AddAsync(entry with { Kind = "submit" }, cancellationToken);
            await ledger.AddAsync(entry with { Kind = "job-observed-" + job.Phase }, cancellationToken);
            if (role == "seed")
            {
                await WriteMarkerAsync(Path.Combine(p.Directory, "entered.json"), MakeMarker(p, entry.Instance), cancellationToken);
                await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, TimeProvider.System, CancellationToken.None);
            }
            await BoundaryAsync(p, entry.Instance, cancellationToken);
            await ledger.AddAsync(entry with { Kind = "physical-return" }, cancellationToken);
            return new StepResult.Completed();
        }
    }
    private static ResourceLeaseRequest Request() => ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(ResourcePoolName.Create("X")), ResourceLeaseRequirement.Require(ResourcePoolName.Create("Y"), 2));
    private static DurableWorkflowDefinition<string> Definition(Parameters p) => Workflow.Durable<int>(DefinitionId.Parse(p.Definition), DefinitionVersion.Initial)
        .Init<string>(_ => 0).AcquireResources(Request(), lease => lease.Then<Body>().WithStepTimeout(Timeout)).End().Build();
    private static ServiceProvider Build(IServiceCollection services, Parameters p, Clock clock, Ledger ledger, string role)
    {
        services.AddSingleton<TimeProvider>(clock.TimeProvider).AddTransient(_ => new Body(p, ledger, _.GetRequiredService<IWorkflowEventStore>(), role));
        services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new StructuredExecutionHostOptions { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new DurableResourcePoolOptions { PartitionId = ResourceGovernancePartitionId.Create(p.Nonce), Pools =
                [DurableResourcePoolDefinition.Create(ResourcePoolName.Create("X"), 1, TimeSpan.FromHours(1)), DurableResourcePoolDefinition.Create(ResourcePoolName.Create("Y"), 2, TimeSpan.FromHours(1))] }
        });
        return services.BuildServiceProvider();
    }
    public static async Task WorkerAsync(Func<IServiceCollection> services, Type providerType, Ledger ledger)
    {
        var ct = TestContext.Current.CancellationToken;
        var p = JsonSerializer.Deserialize<Parameters>(Environment.GetEnvironmentVariable("ORCA_R05_PARAMETERS")!)!;
        var role = Environment.GetEnvironmentVariable("ORCA_R05_ROLE")!;
        var clock = new Clock(role == "seed" ? Start : Start + Timeout - (p.Expired ? TimeSpan.Zero : TimeSpan.FromSeconds(1)));
        await using var host = Build(services(), p, clock, ledger, role);
        await host.GetServices<IHostedService>().Single(row => row.GetType().Assembly == providerType.Assembly).StartAsync(ct);
        var events = host.GetRequiredService<IWorkflowEventStore>(); var pools = host.GetRequiredService<IResourcePoolStore>();
        OutcomeProviderClock.Set(events, clock.TimeProvider.GetUtcNow());
        if (role == "seed")
        {
            await pools.GetPoolAsync("X", ct);
            var prior = new ResourcePoolAcquireRequest(InstanceId.Parse(Guid.CreateVersion7().ToString()), "prior", [new("X", 1)], Start, null);
            Assert.Equal(ResourcePoolAcquireStatus.Granted, (await pools.AcquireAsync(prior, ct)).Status);
            await pools.ReleaseAsync(new(prior.HolderInstanceId, prior.HolderKey, Start), ct);
        }
        var definition = Definition(p);
        var port = new BoundaryPort(p, events, host.GetRequiredService<IWorkflowStartIdempotencyStore>(), role) { Inner = events };
        var runtime = new DurableWorkflowRuntime(new DurableCommandProcessor(port, pools), new DurableDefinitionRegistry(host), clock.TimeProvider);
        runtime.RegisterDefinition(definition);
        var handle = await runtime.StartOrGetAsync<string, int>(p.Nonce + "-A", definition.DefinitionId, definition.DefinitionVersion, "start", ct);
        // A bounded visit can end after body completion but before the protected
        // exit. Only follow an evidenced pending wake, just as for the rival.
        var checkpoint = (await events.LoadCheckpointAsync(handle.InstanceId, ct)).Value;
        if (checkpoint.Status == WorkflowInstanceStatus.Running)
        {
            var result = await ProtectedLeaseVisits.DriveAsync(runtime, handle.InstanceId,
                host.GetRequiredService<IWorkflowOutboxStore>(), () => port.LastCommit, ct, afterYield: true);
            Assert.Equal(DurableSegmentOutcome.Terminal, result.Outcome);
            checkpoint = (await events.LoadCheckpointAsync(handle.InstanceId, ct)).Value;
        }
        Assert.Equal("recover", role);
        Assert.Equal(p.Expired ? WorkflowInstanceStatus.Failed : WorkflowInstanceStatus.Completed, checkpoint.Status);
        await WriteMarkerAsync(Path.Combine(p.Directory, "recovered.json"), MakeMarker(p, handle.InstanceId.ToString()), ct);
    }
    private static async Task BoundaryAsync(Parameters p, string instance, CancellationToken ct)
    {
        await WriteMarkerAsync(Path.Combine(p.Directory, "boundary.json"), MakeMarker(p, instance), ct);
        while (!File.Exists(Path.Combine(p.Directory, "resume"))) await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, ct);
    }
    private sealed class BoundaryPort(Parameters p, IWorkflowEventStore events, IWorkflowStartIdempotencyStore starts, string role)
        : OrcaCore.Hosting.Tests.DagEventStoreProbe, IWorkflowStartIdempotencyStore
    {
        internal ProviderCommitBatch? LastCommit { get; private set; }
        public Task<OrcaCore.Abstractions.Primitives.Option<StartedWorkflowIdempotencyRecord>> GetStartedAsync(string key, CancellationToken ct) => starts.GetStartedAsync(key, ct);
        public override async Task<OrcaCore.Abstractions.Primitives.Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken ct)
        {
            var quarantines = batch.Checkpoint is { ContentType: DurableExecutionEnvelopeV2.ContentType } proposed
                ? DurableExecutionEnvelopeV2.Deserialize(proposed.Payload).OwnedObligations.Where(row => row.LeasePhase == "Quarantined").ToArray() : [];
            var prior = quarantines.Length == 0 ? null : (await events.LoadCheckpointAsync(batch.Checkpoint!.InstanceId, ct)).Value;
            var result = await events.AppendAsync(batch, ct);
            if (result.IsSuccess) LastCommit = batch;
            if (result.IsSuccess && batch.Checkpoint is { } checkpoint)
            {
                // Check the persisted deadline before a second provider fence can reject
                // a renewed attempt and prevent the controller from seeing its boundary.
                if (role == "recover" && checkpoint.LastStepPath?.EndsWith(":recovered-attempt", StringComparison.Ordinal) == true)
                {
                    var current = (await events.LoadCheckpointAsync(checkpoint.InstanceId, ct)).Value;
                    Assert.Equal(result.Value.NewVersion, current.StreamVersion);
                    var attempt = Assert.Single(DurableExecutionEnvelopeV2.Deserialize(current.Payload).Fibers,
                        fiber => fiber.AttemptInFlight);
                    Assert.True(attempt.TimeoutDeadline == Start + Timeout,
                        "R05.RecoveredOriginalDeadlineWins: the ambiguity checkpoint must retain the admitted deadline");
                }
                var entries = new List<QuarantineEntry>();
                foreach (var quarantine in quarantines)
                {
                    var previous = Assert.Single(DurableExecutionEnvelopeV2.Deserialize(prior!.Payload).OwnedObligations, row => row.ProtectionToken == quarantine.ProtectionToken);
                    if (previous.LeasePhase == "Quarantined") Assert.Equal(previous.LeaseQuarantinedAt, quarantine.LeaseQuarantinedAt);
                    else
                    {
                        Assert.Equal(prior.StreamVersion, batch.ExpectedVersion);
                        var at = Assert.Single(batch.Events.Select(row => row.OccurredAt).Distinct());
                        Assert.True(quarantine.LeaseQuarantinedAt == at, "R07.ProcessNativeQuarantineTransitionStamp:");
                        entries.Add(new(quarantine.ProtectionToken!, previous.LeasePhase, prior.StreamVersion.Value, at, batch.Events.Select(row => row.EventId).ToArray()));
                    }
                }
                await File.AppendAllTextAsync(Path.Combine(p.Directory, role + "-commits.jsonl"), JsonSerializer.Serialize(new NativeCommit(result.Value.NewVersion.Value, checkpoint.LastStepPath, checkpoint.Status, entries.ToArray())) + "\n", ct);
            }
            if (result.IsSuccess && role == "recover" && p.Expired && batch.Checkpoint?.Status == WorkflowInstanceStatus.Failed)
                await BoundaryAsync(p, batch.Checkpoint.InstanceId.ToString(), ct);
            return result;
        }
    }
    private static Marker MakeMarker(Parameters p, string instance) => new(Environment.ProcessId, p.Nonce, instance,
        Hash(typeof(DurableCommandProcessor).Assembly.Location), Hash(typeof(ResourceSettlementProcessCertification).Assembly.Location));
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    private static async Task WriteMarkerAsync(string path, Marker value, CancellationToken ct)
    { await File.WriteAllBytesAsync(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(value), ct); File.Move(path + ".tmp", path); }
    private sealed class Worker : IAsyncDisposable
    {
        private readonly Process process;
        private readonly Parameters parameters;
        private readonly string role;
        private readonly string workerMethod;
        private readonly Task<string> stdout;
        private readonly Task<string> stderr;
        internal Worker(string assembly, string method, string connection, string schema, string table, Parameters p, string role)
        {
            parameters = p; this.role = role; workerMethod = method;
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { assembly, "-explicit", "only", "-method", method, "-xml", Path.Combine(p.Directory, role + "-xunit.xml") }) start.ArgumentList.Add(argument);
            start.Environment["ORCA_R05_ROLE"] = role;
            start.Environment["ORCA_R05_PARAMETERS"] = JsonSerializer.Serialize(p);
            start.Environment["ORCA_R05_CONNECTION"] = connection; start.Environment["ORCA_R05_SCHEMA"] = schema;
            start.Environment["ORCA_R05_TABLE"] = table;
            process = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the R05 worker.");
            stdout = process.StandardOutput.ReadToEndAsync(); stderr = process.StandardError.ReadToEndAsync();
        }
        internal int Id => process.Id;
        internal bool HasExited => process.HasExited;
        internal int ExitCode => process.ExitCode;
        internal async Task<Marker> WaitForMarkerAsync(string name, CancellationToken ct)
        {
            var path = Path.Combine(parameters.Directory, name);
            while (!File.Exists(path))
            {
                if (process.HasExited) throw new InvalidOperationException($"R05 worker {Id} exited before {name}: {await stdout} {await stderr}");
                await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, ct);
            }
            var marker = JsonSerializer.Deserialize<Marker>(await File.ReadAllTextAsync(path, ct))!;
            Assert.Equal(Id, marker.WorkerPid); Assert.Equal(parameters.Nonce, marker.Nonce); return marker;
        }
        internal async Task<Marker> ExpectPassAsync(string name, CancellationToken ct)
        {
            await process.WaitForExitAsync(ct);
            Assert.True(process.ExitCode == 0, $"R05 worker failed: {await stdout} {await stderr}");
            var xml = System.Xml.Linq.XDocument.Load(Path.Combine(parameters.Directory, role + "-xunit.xml"));
            var assembly = Assert.Single(xml.Root!.Elements("assembly"));
            Assert.Equal("1", assembly.Attribute("total")!.Value); Assert.Equal("1", assembly.Attribute("passed")!.Value);
            Assert.Equal("0", assembly.Attribute("failed")!.Value); Assert.Equal("0", assembly.Attribute("skipped")!.Value);
            Assert.Equal("0", assembly.Attribute("errors")!.Value);
            var test = Assert.Single(assembly.Descendants("test"));
            Assert.Equal(workerMethod, test.Attribute("type")!.Value + "." + test.Attribute("method")!.Value);
            Assert.Equal("Pass", test.Attribute("result")!.Value);
            return await WaitForMarkerAsync(name, ct);
        }
        internal bool KillIssued { get; private set; }
        internal async Task KillAsync()
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); KillIssued = true; }
            await process.WaitForExitAsync(CancellationToken.None);
        }
        public async ValueTask DisposeAsync()
        {
            try
            {
                await KillAsync();
                await File.WriteAllTextAsync(Path.Combine(parameters.Directory, role + ".stdout.log"), await stdout);
                await File.WriteAllTextAsync(Path.Combine(parameters.Directory, role + ".stderr.log"), await stderr);
            }
            finally { process.Dispose(); }
        }
    }
}
