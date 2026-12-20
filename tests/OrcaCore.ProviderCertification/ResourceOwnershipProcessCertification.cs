using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Engine.Durable.Definitions;
using OrcaCore.Engine.Durable.Driver;
using OrcaCore.Engine.Durable.Execution;
using OrcaCore.Engine.Durable.ResourceGovernance;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static class ResourceOwnershipProcessCertification
{
    public sealed record PhysicalEntry(string Instance, string Token, string Operation, int Attempt);
    public sealed record PhysicalCounts(int Entries, int Returns, string? Instance, string? Token, string? Operation, int? Attempt);
    private sealed record Parameters(string Nonce, string Definition, string Partition, int Cut, string Directory);
    private sealed record Ticket(string Id, string Pool, int Units, long Generation, DateTimeOffset ReviewDeadline, bool ReviewMarked);
    private sealed record Marker(int WorkerPid, string Nonce, string Role, int Cut, string Instance, string Partition,
        string Obligation, int Generation, string Fiber, string Scope, string Token, long WorkflowVersion,
        long GovernanceVersion, Ticket[] Tickets, string EngineSha256, string CertificationSha256);

    public static bool IsWorker => Environment.GetEnvironmentVariable("ORCA_R03_PROCESS_ROLE") is "cut" or "recover";

    public static async Task WorkerAsync(Func<IServiceCollection> services, Type providerType,
        Func<PhysicalEntry, bool, CancellationToken, Task> physical)
    {
        var ct = TestContext.Current.CancellationToken;
        var p = JsonSerializer.Deserialize<Parameters>(Environment.GetEnvironmentVariable("ORCA_R03_PROCESS_PARAMETERS")!)!;
        var role = Environment.GetEnvironmentVariable("ORCA_R03_PROCESS_ROLE")!;
        var body = new PhysicalBody(physical);
        await using var host = Build(services(), p, body);
        await host.GetServices<IHostedService>().Single(s => s.GetType().Assembly == providerType.Assembly).StartAsync(ct);
        var events = host.GetRequiredService<IWorkflowEventStore>(); var pools = host.GetRequiredService<IResourcePoolStore>();
        if (role == "cut")
        {
            await pools.GetPoolAsync("X", ct);
            var management = host.GetRequiredService<IDurableResourcePoolManagement>();
            await management.ResizeAsync(ResourcePoolName.Create("X"), 3, ResourcePoolOperationId.Create("prior-up"), ct);
            await management.ResizeAsync(ResourcePoolName.Create("X"), 2, ResourcePoolOperationId.Create("prior-down"), ct);
            var prior = new ResourcePoolAcquireRequest(InstanceId.Parse(Guid.CreateVersion7().ToString()), "prior-X", [new("X", 1)], DateTimeOffset.UtcNow, null);
            Assert.Equal(ResourcePoolAcquireStatus.Granted, (await pools.AcquireAsync(prior, ct)).Status);
            await pools.ReleaseAsync(new(prior.HolderInstanceId, prior.HolderKey, DateTimeOffset.UtcNow), ct);
        }
        var definition = Definition(p);
        var processor = new DurableCommandProcessor(events, pools)
        { LeaseCertificationGate = role == "cut" ? new ProcessGate(p) : NullDurableResourceLeaseCertificationGate.Instance };
        var runtime = new DurableWorkflowRuntime(processor, new DurableDefinitionRegistry(host), TimeProvider.System);
        runtime.RegisterDefinition(definition);
        var handle = await runtime.StartOrGetAsync<string, int>(p.Nonce, definition.DefinitionId, definition.DefinitionVersion, "start", ct);
        for (var turn = 0; turn < 12 && (await events.LoadCheckpointAsync(handle.InstanceId, ct)).Value.Status != WorkflowInstanceStatus.Completed; turn++)
            await runtime.DriveAsync(handle.InstanceId, ct);
        Assert.Equal("recover", role);
        Assert.Equal(WorkflowInstanceStatus.Completed, (await events.LoadCheckpointAsync(handle.InstanceId, ct)).Value.Status);
        await WriteMarkerAsync(Path.Combine(p.Directory, "recover.json"), new Marker(Environment.ProcessId, p.Nonce, role, p.Cut,
            handle.InstanceId.ToString(), p.Partition, "", 0, "", "", "", 0, 0, [], EngineHash(), CertificationHash()), ct);
    }

    public static async Task ControllerAsync(Func<IServiceCollection> services, Type providerType, string workerAssembly,
        string workerMethod, string connection, string schema, string counter, int cut,
        Func<CancellationToken, Task<PhysicalCounts>> counts)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(3)); var ct = timeout.Token;
        var nonce = "r03-" + Guid.CreateVersion7().ToString("N");
        var root = Environment.GetEnvironmentVariable("ORCA_R03_PROCESS_OUTPUT") ?? Path.Combine(Path.GetTempPath(), "orca-r03-process");
        var directory = Path.Combine(root, nonce); System.IO.Directory.CreateDirectory(directory);
        var p = new Parameters(nonce, Guid.CreateVersion7().ToString(), nonce, cut, directory);
        await using var first = new Worker(workerAssembly, workerMethod, connection, schema, counter, p, "cut");
        var marker = await first.WaitForMarkerAsync("cut.json", ct);
        Assert.Equal("cut", marker.Role); Assert.Equal(cut, marker.Cut);
        Assert.Equal(p.Partition, marker.Partition); Assert.Equal(EngineHash(), marker.EngineSha256); Assert.Equal(CertificationHash(), marker.CertificationSha256);
        var atCut = await counts(ct); Assert.Equal((0, 0), (atCut.Entries, atCut.Returns));
        await using var reader = Build(services(), p, new PhysicalBody((_, _, _) => throw new InvalidOperationException("Controller cannot enter a body.")));
        var events = reader.GetRequiredService<IWorkflowEventStore>(); var pools = reader.GetRequiredService<IResourcePoolStore>();
        var governance = reader.GetRequiredService<IDurableResourceGovernanceStore>(); var partition = ResourceGovernancePartitionId.Create(p.Partition);
        var instance = InstanceId.Parse(marker.Instance); var checkpoint = (await events.LoadCheckpointAsync(instance, ct)).Value;
        var envelope = DurableExecutionEnvelopeV2.Deserialize(checkpoint.Payload); var lease = Assert.Single(envelope.OwnedObligations);
        Assert.Equal(marker.Obligation, lease.ObligationId); Assert.Equal(marker.Token, lease.ProtectionToken);
        Assert.Equal(marker.Fiber, lease.FiberId); Assert.Equal(marker.Scope, lease.ScopeId ?? "root");
        Assert.Equal(marker.Generation, envelope.ContinueAsNewGeneration);
        Assert.Equal(marker.WorkflowVersion, checkpoint.StreamVersion.Value);
        var stream = await governance.LoadAsync(partition, ct);
        Assert.Equal(marker.GovernanceVersion, stream.Version);
        var liveHead = await governance.LoadLatestAsync(partition, ct);
        Assert.Equal(marker.GovernanceVersion, liveHead.Version);
        var causal = Assert.Single(stream.Records, r => r.Sequence == marker.GovernanceVersion);
        Assert.Equal(causal.Checksum, liveHead.Record!.Checksum);
        using var stateAtCut = JsonDocument.Parse(causal.Payload);
        var state = stateAtCut.RootElement.GetProperty("State");
        Assert.Equal(cut == 3 ? 1 : 0, state.GetProperty("OwnershipConfirmations").GetArrayLength());
        var original = state.GetProperty("Tickets").EnumerateArray().OrderBy(t => t.GetProperty("PoolName").GetString()).ToArray();
        if (cut == 0)
        { Assert.Empty(original); Assert.Empty(marker.Tickets); Assert.Empty(checkpoint.RuntimeState.ActiveResourceTickets); }
        else
        {
            Assert.Equal(2, original.Length); Assert.Equal(2, marker.Tickets.Length);
            Assert.Equal(original.Select(t => (t.GetProperty("TicketId").GetString(), t.GetProperty("PoolName").GetString(),
                t.GetProperty("Units").GetInt32(), t.GetProperty("ProviderGeneration").GetInt64())),
                marker.Tickets.Select(t => ((string?)t.Id, (string?)t.Pool, t.Units, t.Generation)));
            Assert.Equal(new[] { ("X", 1), ("Y", 2) }, marker.Tickets.Select(t => (t.Pool, t.Units)));
            Assert.NotEqual(marker.Tickets[0].Generation, marker.Tickets[1].Generation);
            Assert.Equal(original.Select(t => (t.GetProperty("ReviewDeadline").GetDateTimeOffset(), t.GetProperty("ReviewMarked").GetBoolean())),
                marker.Tickets.Select(t => (t.ReviewDeadline, t.ReviewMarked)));
            foreach (var ticket in original)
            {
                Assert.Equal(marker.Instance, ticket.GetProperty("InstanceId").GetString());
                Assert.Equal(lease.HolderKey, ticket.GetProperty("HolderKey").GetString());
                Assert.Equal(marker.Token, ticket.GetProperty("ProtectionToken").GetString());
                Assert.Equal(lease.FiberId, ticket.GetProperty("FiberOccurrence").GetString());
                Assert.Equal(lease.ScopeId, ticket.GetProperty("ScopeOccurrence").GetString());
            }
            Assert.Equal(cut >= 2 ? "Held" : "Queued", lease.LeasePhase);
            Assert.Equal(cut >= 2 ? 2 : 0, checkpoint.RuntimeState.ActiveResourceTickets.Count);
            Assert.True(marker.GovernanceVersion > marker.Tickets.Max(t => t.Generation));
        }
        Assert.Equal(cut >= 2 ? 1 : 0, (await events.LoadTailAsync(new(instance), StreamVersion.Empty, ct)).OfType<WorkflowResourcePoolAcquiredEvent>().Count());
        await File.WriteAllBytesAsync(Path.Combine(directory, "causal-governance.json"), causal.Payload.ToArray(), ct);
        await File.WriteAllBytesAsync(Path.Combine(directory, "workflow-at-cut.json"), JsonSerializer.SerializeToUtf8Bytes(checkpoint), ct);
        Assert.False(first.HasExited);
        await first.KillAsync(); Assert.True(first.HasExited); Assert.True(first.KillIssued);
        var afterDeath = await counts(ct); Assert.Equal((0, 0), (afterDeath.Entries, afterDeath.Returns));
        // A killed process cannot hand back its grant. Wait for the database itself
        // to observe expiry, retaining the original authority row and ticket evidence.
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(events);
        var dead = await authority.UpdateAuthorityAsync(instance.Value,
            (row, _) => (row.Current, row.Until, Dispatched: row.Activity.Values.Any(
                activity => activity.Dispatch.Protected && activity.Returned is null)), ct);
        var grant = Assert.IsType<ExecutionGrant>(dead.Current);
        Assert.False(dead.Dispatched);
        DateTimeOffset observedAt;
        while ((observedAt = await authority.UtcNowAsync(ct)) < dead.Until)
            await Task.Delay(dead.Until - observedAt, TimeProvider.System, ct);
        Assert.False(await authority.UpdateAuthorityAsync(instance.Value,
            (row, now) => row.Owns(grant, now), ct));
        Assert.Equal(marker.WorkflowVersion, (await events.LoadCheckpointAsync(instance, ct)).Value.StreamVersion.Value);
        await using var recovered = new Worker(workerAssembly, workerMethod, connection, schema, counter, p, "recover");
        var recoveredMarker = await recovered.ExpectPassAsync("recover.json", ct);
        Assert.NotEqual(first.Id, recovered.Id); Assert.Equal(instance.ToString(), recoveredMarker.Instance);
        Assert.Equal(marker.EngineSha256, recoveredMarker.EngineSha256); Assert.Equal(marker.CertificationSha256, recoveredMarker.CertificationSha256);
        var physical = await counts(ct); Assert.Equal((1, 1), (physical.Entries, physical.Returns));
        Assert.Equal(marker.Instance, physical.Instance); Assert.Equal(marker.Token, physical.Token);
        Assert.False(string.IsNullOrWhiteSpace(physical.Operation)); Assert.Equal(1, physical.Attempt);
        var final = (await events.LoadCheckpointAsync(instance, ct)).Value;
        Assert.Equal(WorkflowInstanceStatus.Completed, final.Status);
        var history = await events.LoadTailAsync(new(instance), StreamVersion.Empty, ct);
        var acquired = Assert.Single(history.OfType<WorkflowResourcePoolAcquiredEvent>());
        var released = Assert.Single(history.OfType<WorkflowResourcePoolReleasedEvent>());
        Assert.Equal(acquired.Tickets.OrderBy(t => t.PoolName), released.Tickets.OrderBy(t => t.PoolName));
        Assert.Equal(new[] { ("X", 1), ("Y", 2) }, acquired.Tickets.OrderBy(t => t.PoolName).Select(t => (t.PoolName, t.Count)));
        if (cut != 0)
        {
            Assert.Equal(marker.Tickets.Select(t => (t.Id, t.Pool, t.Units, t.Generation, t.ReviewDeadline, t.ReviewMarked)),
                acquired.Tickets.OrderBy(t => t.PoolName).Select(t => (t.TicketId.ToString("N"), t.PoolName, t.Count, t.ProviderGeneration, t.ReviewDeadline!.Value, t.ReviewMarked)));
            foreach (var ticket in acquired.Tickets)
            {
                var saved = original.Single(t => t.GetProperty("PoolName").GetString() == ticket.PoolName);
                Assert.Equal(instance, ticket.HolderInstanceId); Assert.Equal(lease.HolderKey, ticket.HolderKey);
                Assert.Equal(lease.FiberId, ticket.FiberId?.Value); Assert.Equal(lease.ScopeId, ticket.ScopeId?.Value);
                Assert.Equal(saved.GetProperty("AcquiredAt").GetDateTimeOffset(), ticket.AcquiredAt);
                Assert.Equal(saved.GetProperty("ExpiresAt").ValueKind == JsonValueKind.Null ? (DateTimeOffset?)null : saved.GetProperty("ExpiresAt").GetDateTimeOffset(), ticket.ExpiresAt);
            }
        }
        var receipt = (await pools.GetReleaseEvidenceAsync(LeaseProtectionToken.Parse(marker.Token), ct)).Value;
        Assert.Equal(acquired.Tickets.OrderBy(t => t.PoolName), receipt.ReleasedTickets.OrderBy(t => t.PoolName));
        Assert.Empty((await pools.ListPoolsAsync(ct)).SelectMany(pool => pool.HeldTickets));
        var all = await governance.LoadAsync(partition, ct);
        Assert.Single(all.Records, record =>
        { using var raw = JsonDocument.Parse(record.Payload); return raw.RootElement.GetProperty("Operation").GetString() == "active-ownership-confirmed"; });
        var rival = new ResourcePoolAcquireRequest(InstanceId.Parse(Guid.CreateVersion7().ToString()), "rival", [new("X", 1), new("Y", 2)], DateTimeOffset.UtcNow, null);
        var successor = await pools.AcquireAsync(rival, ct); Assert.Equal(ResourcePoolAcquireStatus.Granted, successor.Status);
        Assert.Equal(new[] { ("X", 1), ("Y", 2) }, successor.Tickets.OrderBy(t => t.PoolName).Select(t => (t.PoolName, t.Count)));
        foreach (var ticket in successor.Tickets)
        {
            var prior = acquired.Tickets.Single(t => t.PoolName == ticket.PoolName);
            Assert.NotEqual(prior.TicketId, ticket.TicketId); Assert.Equal(prior.ProviderGeneration + 1, ticket.ProviderGeneration);
        }
        await File.WriteAllBytesAsync(Path.Combine(directory, "verified.json"), JsonSerializer.SerializeToUtf8Bytes(new
        { nonce, cut, firstPid = first.Id, recoveredPid = recovered.Id, firstKilled = first.KillIssued, firstExitCode = first.ExitCode, recovered.ExitCode, afterDeath,
            expiredEpoch = grant.Epoch, expiredAt = dead.Until, observedAt,
            physical = await counts(ct), acquired = acquired.Tickets, released = released.Tickets, successor = successor.Tickets,
            finalWorkflowVersion = final.StreamVersion.Value, confirmationCommits = 1, engineSha256 = EngineHash(), certificationSha256 = CertificationHash() }), ct);
        TestContext.Current.TestOutputHelper?.WriteLine($"R03 process cut={cut}; first PID={first.Id} killed; recovered PID={recovered.Id}; physical entries/returns=1/1; evidence={directory}");
    }

    private static ServiceProvider Build(IServiceCollection services, Parameters p, PhysicalBody body)
    {
        services.AddSingleton(body);
        services.AddOrcaCoreDurableEngine(new DurableEngineHostOptions
        {
            StructuredExecution = new StructuredExecutionHostOptions { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
            ResourcePools = new DurableResourcePoolOptions { PartitionId = ResourceGovernancePartitionId.Create(p.Partition),
                Pools = [DurableResourcePoolDefinition.Create(ResourcePoolName.Create("X"), 2, TimeSpan.FromHours(1)),
                    DurableResourcePoolDefinition.Create(ResourcePoolName.Create("Y"), 2, TimeSpan.FromHours(2))] }
        });
        return services.BuildServiceProvider();
    }
    private static DurableWorkflowDefinition<string> Definition(Parameters p) => Workflow.Durable<int>(DefinitionId.Parse(p.Definition), DefinitionVersion.Initial)
        .Init<string>(_ => 0).AcquireResources(ResourceLeaseRequest.Create(ResourceLeaseRequirement.Require(ResourcePoolName.Create("X")),
            ResourceLeaseRequirement.Require(ResourcePoolName.Create("Y"), 2)), lease => lease.Then<PhysicalBody>()).End().Build();
    private static string EngineHash() => Hash(typeof(DurableCommandProcessor).Assembly.Location);
    private static string CertificationHash() => Hash(typeof(ResourceOwnershipProcessCertification).Assembly.Location);
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    private static async Task WriteMarkerAsync(string path, Marker value, CancellationToken ct)
    { await File.WriteAllBytesAsync(path + ".tmp", JsonSerializer.SerializeToUtf8Bytes(value), ct); File.Move(path + ".tmp", path); }
    private sealed class PhysicalBody(Func<PhysicalEntry, bool, CancellationToken, Task> physical) : IStep<int>
    {
        public async ValueTask<StepResult> ExecuteAsync(StepContext<int> context, CancellationToken cancellationToken)
        {
            var entry = new PhysicalEntry(context.Execution.WorkflowInstanceId.ToString(), context.ResourceLease!.ProtectionToken.Value,
                context.Execution.OperationId.Value, context.Execution.AttemptNumber);
            await physical(entry, true, cancellationToken); await physical(entry, false, cancellationToken);
            return new StepResult.Completed();
        }
    }
    private sealed class ProcessGate(Parameters p) : IDurableResourceLeaseCertificationGate
    {
        public async ValueTask OnPostCommitAsync(DurableResourceLeaseCommitBarrierFact fact, CancellationToken cancellationToken = default)
        {
            if ((int)fact.Barrier != p.Cut) return;
            await WriteMarkerAsync(Path.Combine(p.Directory, "cut.json"), new Marker(Environment.ProcessId, p.Nonce, "cut", p.Cut,
                fact.InstanceId.ToString(), fact.PartitionId.Value, fact.ObligationId, fact.Generation, fact.FiberOccurrence, fact.ScopeOccurrence,
                fact.LeaseProtectionToken.Value, fact.WorkflowVersion, fact.GovernanceVersion, fact.Tickets.Select(t =>
                    new Ticket(t.TicketId, t.Pool.Value, t.Units, t.ProviderGeneration, t.ReviewDeadline, t.ReviewMarked)).ToArray(), EngineHash(), CertificationHash()), cancellationToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, TimeProvider.System, cancellationToken);
        }
    }
    private sealed class Worker : IAsyncDisposable
    {
        private readonly Process process;
        private readonly Parameters parameters;
        private readonly string role;
        private readonly string workerMethod;
        private readonly Task<string> stdout;
        private readonly Task<string> stderr;
        internal Worker(string assembly, string method, string connection, string schema, string counter, Parameters p, string role)
        {
            parameters = p; this.role = role; workerMethod = method;
            var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { assembly, "-explicit", "only", "-method", method, "-xml", Path.Combine(p.Directory, role + "-xunit.xml") }) start.ArgumentList.Add(argument);
            start.Environment["ORCA_R03_PROCESS_ROLE"] = role;
            start.Environment["ORCA_R03_PROCESS_PARAMETERS"] = JsonSerializer.Serialize(p);
            start.Environment["ORCA_R03_PROCESS_CONNECTION"] = connection; start.Environment["ORCA_R03_PROCESS_SCHEMA"] = schema;
            start.Environment["ORCA_R03_PROCESS_COUNTER"] = counter;
            process = Process.Start(start) ?? throw new InvalidOperationException("Could not launch the R03 worker.");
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
                if (process.HasExited) throw new InvalidOperationException($"R03 worker {Id} exited before {name}: {await stdout} {await stderr}");
                await Task.Delay(TimeSpan.FromMilliseconds(50), TimeProvider.System, ct);
            }
            var marker = JsonSerializer.Deserialize<Marker>(await File.ReadAllTextAsync(path, ct))!;
            Assert.Equal(Id, marker.WorkerPid); Assert.Equal(parameters.Nonce, marker.Nonce); return marker;
        }
        internal async Task<Marker> ExpectPassAsync(string name, CancellationToken ct)
        {
            await process.WaitForExitAsync(ct);
            Assert.True(process.ExitCode == 0, $"R03 worker failed: {await stdout} {await stderr}");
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
