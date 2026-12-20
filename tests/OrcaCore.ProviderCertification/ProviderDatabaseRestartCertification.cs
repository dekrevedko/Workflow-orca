using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Provider.Abstractions.ResourceGovernance;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static class ProviderDatabaseRestartCertification
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public sealed record NativeIdentity(string Provider, string Boot, string Server, string Database, string DatabaseId, string Marker, int Session, string Version);
    public sealed record DockerCommand(string[] Arguments, int Pid, int Exit, bool Joined, string Stdout, string Stderr);

    public sealed class Scenario : IDisposable
    {
        private readonly Func<IServiceCollection> create;
        private readonly DurableWorkflowDefinition<int, int> definition;
        private readonly StartIdempotencyKey key;
        private int effects;
        private readonly Process process = Process.GetCurrentProcess();
        public string ClientNonce { get; } = Guid.NewGuid().ToString("N");
        public int ClientPid => process.Id;
        public DateTimeOffset ClientBorn { get; }
        public ProviderCommitBatch Seed { get; private set; } = null!;
        public ProviderCommitBatch Canary { get; private set; } = null!;
        public ProviderCommitBatch Candidate { get; } = ProviderNativeFaultCertification.WorkflowBatch();
        public OutboxWrite ClaimA { get; private set; } = null!;
        public DateTimeOffset T0 { get; } = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        public TimeSpan Lease { get; } = TimeSpan.FromMinutes(10);
        public Scenario(Func<IServiceCollection> create)
        {
            this.create = create; ClientBorn = process.StartTime.ToUniversalTime();
            key = StartIdempotencyKey.Create("P04-" + Guid.NewGuid().ToString("N"));
            definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
                .Init<int>(v => { Interlocked.Increment(ref effects); return v; }).End(v => v.Value + 1).Build();
        }
        public async Task SeedAsync(IWorkflowEventStore store, ICheckpointGuardedResourceGovernanceStore governance, CancellationToken token)
        {
            Seed = await ProviderResponseFaultCertification.SeedPendingStartAsync(create, definition, 41, key, token);
            Assert.Equal(0, effects);
            await ProviderResponseFaultCertification.VerifyPendingStartAsync(create, Seed, key, "41"u8.ToArray(), token);
            Canary = ProviderNativeFaultCertification.WorkflowBatch();
            Assert.True((await store.AppendAsync(Canary, token)).IsSuccess);
            await ProviderNativeFaultCertification.VerifyWorkflowAsync(store, Canary, token);
            var bytes = "P04 retained provider governance journal"u8.ToArray();
            var record = ResourceGovernanceRecord.FromPersisted(1, ResourceGovernanceRecord.V1Format, bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)));
            Assert.Equal(new ResourceGovernanceAppendResult.Committed(1), await governance.AppendAsync(ResourceGovernancePartitionId.Create("p04-retained"), 0, [record], token));
            var journal = await governance.LoadAsync(ResourceGovernancePartitionId.Create("p04-retained"), token);
            Assert.Equal(1, journal.Version); var saved = Assert.Single(journal.Records);
            Assert.Equal(record.Sequence, saved.Sequence); Assert.Equal(record.Checksum, saved.Checksum); Assert.Equal(bytes, saved.Payload.ToArray());
            var intended = Assert.Single(Seed.OutboxRecords, w => w.Kind == OutboxKinds.Continue);
            // Claim time is sampled in the provider transaction. Changing only
            // the caller's request time cannot advance a competing lease.
            EventStoreCertificationTests.SetClaimClock((IWorkflowOutboxStore)store, () => T0);
            var activation = Assert.IsType<WorkerActivation>(Seed.Activation);
            capabilities = new WorkerCapabilities(((IWorkflowContractCatalog)store).Incarnation,
                new HashSet<string> { activation.Definition }, new HashSet<string> { activation.Execution },
                new HashSet<string>(), new HashSet<string>());
            ClaimA = Assert.Single(await ((IWorkflowOutboxStore)store).ClaimAsync(Request(T0), token));
            Assert.Equal(intended.OutboxRecordId, ClaimA.OutboxRecordId); Assert.Equal(intended.Payload, ClaimA.Payload);
            Assert.Equal(1, ClaimA.DispatchAttempt);
        }
        private WorkerCapabilities capabilities = null!;
        private OutboxClaimRequest Request(DateTimeOffset at) => new(1, at, Lease) { Capabilities = capabilities, KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue) };
        public object Alive(int expectedEffects = 0)
        {
            Assert.False(process.HasExited); Assert.Equal(Environment.ProcessId, process.Id);
            Assert.Equal(ClientBorn, new DateTimeOffset(process.StartTime.ToUniversalTime()));
            Assert.Equal(expectedEffects, effects);
            return new { pid = process.Id, born = process.StartTime.ToUniversalTime(), hasExited = process.HasExited, nonce = ClientNonce, effects };
        }
        public void Claimed(SortedDictionary<string, string[]> frame, bool sqlServer, int attempt)
        {
            var row = SelectedOutbox(frame, ClaimA.OutboxRecordId, sqlServer);
            Assert.Equal(sqlServer ? "2" : "Claimed", row.GetProperty("state").ToString());
            Assert.Equal(attempt, sqlServer ? row.GetProperty("write").GetProperty("dispatchAttempt").GetInt32() : row.GetProperty("dispatch_attempt").GetInt32());
            Assert.Equal(ClaimA.Payload, (sqlServer ? row.GetProperty("write").GetProperty("payload") : row.GetProperty("payload")).GetBytesFromBase64());
            Assert.Equal(T0.Add(Lease * attempt), row.GetProperty(sqlServer ? "claimedUntil" : "claimed_until").GetDateTimeOffset());
        }
        public async Task<object> RecoverAsync(IWorkflowOutboxStore originalA, IWorkflowEventStore coldB,
            Func<Task<SortedDictionary<string, string[]>>> read, bool sqlServer, CancellationToken token)
        {
            var clientBeforeRecovery = Alive();
            var before = await read(); Claimed(before, sqlServer, 1);
            AssertCandidateAbsent(before);
            var earlyRequest = Request(T0.Add(Lease).AddSeconds(-1));
            EventStoreCertificationTests.SetClaimClock((IWorkflowOutboxStore)coldB, () => T0.Add(Lease).AddSeconds(-1));
            var earlyResult = await ((IWorkflowOutboxStore)coldB).ClaimAsync(earlyRequest, token);
            Assert.Empty(earlyResult);
            var early = await read(); LogicalEqual(before, early, sqlServer);
            var reclaimRequest = Request(T0.Add(Lease));
            EventStoreCertificationTests.SetClaimClock((IWorkflowOutboxStore)coldB, () => T0.Add(Lease));
            var reclaimed = await ((IWorkflowOutboxStore)coldB).ClaimAsync(reclaimRequest, token);
            var b = Assert.Single(reclaimed);
            Assert.Equal(ClaimA.OutboxRecordId, b.OutboxRecordId); Assert.Equal(ClaimA.Payload, b.Payload); Assert.Equal(2, b.DispatchAttempt);
            var owned = await read(); Claimed(owned, sqlServer, 2);
            ClaimOnly(before, owned, ClaimA.OutboxRecordId, sqlServer);
            var staleReleaseApplied = await originalA.ReleaseAsync(ClaimA.OutboxRecordId, ClaimA.DispatchAttempt, token);
            Assert.False(staleReleaseApplied, "[P04.StaleRelease] Old A cannot release the live B claim.");
            var afterRelease = await read(); LogicalEqual(owned, afterRelease, sqlServer);
            var staleMarkApplied = await originalA.MarkAsync(ClaimA.OutboxRecordId, ClaimA.DispatchAttempt, OutboxRecordState.Dispatched, token);
            Assert.False(staleMarkApplied, "[P04.StaleMark] Old A cannot mark the live B claim.");
            var afterMark = await read(); LogicalEqual(owned, afterMark, sqlServer); Claimed(afterMark, sqlServer, 2);
            var publicRecovery = await ProviderResponseFaultCertification.ResumePendingStartAsync(create, definition, 41, 42, key, Seed.StreamId.InstanceId, token);
            Assert.Equal(1, effects);
            var currentMarkApplied = await ((IWorkflowOutboxStore)coldB).MarkAsync(b.OutboxRecordId, b.DispatchAttempt, OutboxRecordState.Dispatched, token);
            Assert.True(currentMarkApplied);
            var terminalOldReleaseApplied = await originalA.ReleaseAsync(ClaimA.OutboxRecordId, ClaimA.DispatchAttempt, token);
            Assert.False(terminalOldReleaseApplied);
            var terminal = await read();
            var final = SelectedOutbox(terminal, b.OutboxRecordId, sqlServer);
            Assert.Equal(sqlServer ? "1" : "Dispatched", final.GetProperty("state").ToString());
            Assert.Equal(b.Payload, (sqlServer ? final.GetProperty("write").GetProperty("payload") : final.GetProperty("payload")).GetBytesFromBase64());
            Assert.Equal(OutboxKinds.Continue, (sqlServer ? final.GetProperty("write").GetProperty("kind") : final.GetProperty("kind")).GetString());
            Assert.Equal(2, sqlServer ? final.GetProperty("write").GetProperty("dispatchAttempt").GetInt32() : final.GetProperty("dispatch_attempt").GetInt32());
            Assert.Equal(JsonValueKind.Null, final.GetProperty(sqlServer ? "claimedUntil" : "claimed_until").ValueKind);
            AssertPreserved(before, terminal, sqlServer); AssertCandidateAbsent(terminal);
            await ProviderNativeFaultCertification.VerifyWorkflowAsync(coldB, Canary, token);
            var facts = await coldB.LoadTailAsync(Seed.StreamId, StreamVersion.Empty, token);
            Assert.Equal(Assert.Single(Seed.Events).EventId, Assert.Single(facts.OfType<WorkflowStartedEvent>()).EventId);
            Assert.Single(facts.OfType<WorkflowCompletedEvent>()); Assert.Single(facts.OfType<WorkflowTerminalEvent>());
            Assert.Equal(WorkflowInstanceStatus.Completed, (await coldB.LoadCheckpointAsync(Seed.StreamId.InstanceId, token)).Value.Status);
            GC.KeepAlive(originalA);
            var clientAfterRecovery = Alive(1);
            return new { claimA = ClaimA, claimB = b, t0 = T0, expiryA = T0.Add(Lease), early, owned, afterRelease, afterMark, terminal,
                earlyRequest, reclaimRequest, earlyResult, reclaimed, staleReleaseApplied, staleMarkApplied, currentMarkApplied, terminalOldReleaseApplied,
                finalFacts = facts.Select(f => f.GetType().Name), effects, seed = Seed, canary = Canary, candidate = Candidate,
                clientPid = ClientPid, clientBorn = ClientBorn, clientNonce = ClientNonce, clientBeforeRecovery, clientAfterRecovery, publicRecovery };
        }
        public void AssertCandidateAbsent(SortedDictionary<string, string[]> frame) => Assert.False(
            frame.Values.SelectMany(r => r).Any(r => r.Contains(Candidate.StreamId.InstanceId.ToString(), StringComparison.OrdinalIgnoreCase)),
            "[P04.CandidateAbsent] The separately staged transaction must have no committed record.");
        private void AssertPreserved(SortedDictionary<string, string[]> before, SortedDictionary<string, string[]> after, bool sqlServer)
        {
            foreach (var key in before.Keys)
            {
                if (key.StartsWith("doc:resource-governance:", StringComparison.Ordinal) || key.StartsWith("orcacore_resource_governance_", StringComparison.Ordinal) || key == "p04_store_identity")
                    Assert.Equal(before[key], after[key]);
                else if (!sqlServer || key.StartsWith("doc:workflow:", StringComparison.Ordinal))
                {
                    var id = Canary.StreamId.InstanceId.ToString();
                    Assert.Equal(before[key].Where(r => r.Contains(id, StringComparison.OrdinalIgnoreCase)), after[key].Where(r => r.Contains(id, StringComparison.OrdinalIgnoreCase)));
                }
            }
        }
        public void Dispose() => process.Dispose();
    }

    public static JsonElement SelectedOutbox(SortedDictionary<string, string[]> frame, OutboxRecordId id, bool sqlServer) =>
        Assert.Single(frame[sqlServer ? "doc:workflow:outbox" : "orcacore_outbox"].Select(r => JsonSerializer.Deserialize<JsonElement>(r)), r =>
            (sqlServer ? r.GetProperty("write").GetProperty("outboxRecordId") : r.GetProperty("outbox_record_id")).GetGuid() == id.Value);

    public static void LogicalEqual(SortedDictionary<string, string[]> before, SortedDictionary<string, string[]> after, bool sqlServer)
    {
        if (!sqlServer) { ProviderNativeFaultCertification.EqualFrame(before, after); return; }
        var left = new SortedDictionary<string, string[]>(before, StringComparer.Ordinal); left.Remove("orcacore_provider_state");
        var right = new SortedDictionary<string, string[]>(after, StringComparer.Ordinal); right.Remove("orcacore_provider_state");
        ProviderNativeFaultCertification.EqualFrame(left, right);
        // SQL mutating-port no-ops may rewrite document revision/updated_at, but no payload.
        string[] Payloads(SortedDictionary<string, string[]> f) => f["orcacore_provider_state"].Select(r => JsonSerializer.Deserialize<JsonElement>(r))
            .Select(r => r.GetProperty("state_key").GetString() + ":" + r.GetProperty("payload_format").GetInt32() + ":" + r.GetProperty("payload_json").GetString()).Order().ToArray();
        Assert.Equal(Payloads(before), Payloads(after));
    }
    public static void ClaimOnly(SortedDictionary<string, string[]> before, SortedDictionary<string, string[]> after, OutboxRecordId id, bool sqlServer)
    {
        var key = sqlServer ? "doc:workflow:outbox" : "orcacore_outbox";
        var left = new SortedDictionary<string, string[]>(before, StringComparer.Ordinal);
        var right = new SortedDictionary<string, string[]>(after, StringComparer.Ordinal);
        if (sqlServer)
        {
            left.Remove("orcacore_provider_state"); right.Remove("orcacore_provider_state");
            string[] Metadata(SortedDictionary<string, string[]> f) => f["orcacore_provider_state"].Select(r => JsonSerializer.Deserialize<JsonElement>(r))
                .Select(r => r.GetProperty("state_key").GetString() + ":" + r.GetProperty("payload_format").GetInt32()).Order().ToArray();
            Assert.Equal(Metadata(before), Metadata(after));
        }
        left[key] = before[key].Where(r => !r.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase)).ToArray();
        right[key] = after[key].Where(r => !r.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase)).ToArray();
        ProviderNativeFaultCertification.EqualFrame(left, right);
        var turn = sqlServer ? "workerTurn" : "worker_turn";
        Assert.True(SelectedOutbox(after, id, sqlServer).GetProperty(turn).GetInt64() >
            SelectedOutbox(before, id, sqlServer).GetProperty(turn).GetInt64());
        JsonNode Normalize(SortedDictionary<string, string[]> frame)
        {
            var node = JsonNode.Parse(SelectedOutbox(frame, id, sqlServer).GetRawText())!.AsObject();
            node.Remove(turn);
            node.Remove(sqlServer ? "claimedUntil" : "claimed_until");
            if (sqlServer) node["write"]!.AsObject().Remove("dispatchAttempt"); else node.Remove("dispatch_attempt");
            return node;
        }
        Assert.True(JsonNode.DeepEquals(Normalize(before), Normalize(after)), "[P04.ReclaimDelta] Only the selected claim attempt, turn and expiry may change.");
    }
    public static void SameStore(NativeIdentity before, NativeIdentity after) => Assert.True(
        before.Provider == after.Provider && before.Server == after.Server && before.Database == after.Database &&
        before.DatabaseId == after.DatabaseId && before.Marker == after.Marker && before.Version == after.Version &&
        !string.IsNullOrEmpty(before.Marker) && !string.IsNullOrEmpty(before.Version),
        "[P04.SameStore] Recovery must retain the exact native database and durable marker.");
    public static void BootChanged(NativeIdentity before, NativeIdentity after) => Assert.True(
        before.Provider == after.Provider && before.Boot != after.Boot && !string.IsNullOrEmpty(before.Boot) && !string.IsNullOrEmpty(after.Boot),
        "[P04.BootChanged] A fresh connection to the same running engine is not a reboot.");
    public static void IdentityControls(NativeIdentity before, NativeIdentity reconnected, NativeIdentity wrongDatabase)
    {
        var boot = Record.Exception(() => BootChanged(before, reconnected));
        Assert.NotNull(boot); Assert.Contains("[P04.BootChanged]", boot.Message, StringComparison.Ordinal);
        SameStore(before, reconnected);
        var wrong = Record.Exception(() => SameStore(before, wrongDatabase));
        Assert.NotNull(wrong); Assert.Contains("[P04.SameStore]", wrong.Message, StringComparison.Ordinal);
        Assert.NotEqual(before.Marker, wrongDatabase.Marker); SameStore(before, reconnected);
    }
    public static async Task<DockerCommand> DockerAsync(string[] arguments, CancellationToken token)
    {
        var start = new ProcessStartInfo("docker") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start owned Docker command.");
        Task<string>? stdout = null; Task<string>? stderr = null;
        Exception? primary = null; var cleanupErrors = new List<Exception>();
        try
        {
            stdout = process.StandardOutput.ReadToEndAsync(); stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync(token);
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception error) { cleanupErrors.Add(error); }
            finally
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (Exception error) { cleanupErrors.Add(error); }
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                try { await process.WaitForExitAsync(cleanup.Token); }
                catch (Exception error) { cleanupErrors.Add(error); }
            }
            if (primary is null && cleanupErrors.Count > 0) throw new AggregateException("Owned Docker child cleanup failed.", cleanupErrors);
        }
        var result = new DockerCommand(arguments, process.Id, process.ExitCode, process.HasExited, await stdout!, await stderr!);
        Assert.Equal(0, result.Exit); return result;
    }
    public static async Task<JsonElement> InspectAsync(string id, List<DockerCommand> commands, CancellationToken token)
    {
        Assert.Equal(64, id.Length); Assert.All(id, c => Assert.True(char.IsAsciiHexDigit(c)));
        var command = await DockerAsync(["inspect", "--format", "{\"id\":{{json .Id}},\"image\":{{json .Image}},\"state\":{{json .State}},\"restartCount\":{{json .RestartCount}},\"mounts\":{{json .Mounts}},\"ports\":{{json .NetworkSettings.Ports}},\"bindings\":{{json .HostConfig.PortBindings}},\"networks\":{{json .NetworkSettings.Networks}},\"entrypoint\":{{json (index .Config \"Entrypoint\")}},\"command\":{{json (index .Config \"Cmd\")}}}", id], token);
        commands.Add(command); var inspect = JsonSerializer.Deserialize<JsonElement>(command.Stdout); Assert.Equal(id, inspect.GetProperty("id").GetString()); return inspect;
    }
    public static void RetainedDocker(JsonElement before, JsonElement stopped, JsonElement after, string destination)
    {
        foreach (var field in new[] { "id", "image" })
        {
            Assert.Equal(before.GetProperty(field).GetRawText(), stopped.GetProperty(field).GetRawText());
            Assert.Equal(before.GetProperty(field).GetRawText(), after.GetProperty(field).GetRawText());
        }
        string Mount(JsonElement value) => Assert.Single(value.GetProperty("mounts").EnumerateArray(), m => m.GetProperty("Destination").GetString() == destination).GetRawText();
        Assert.Equal(Mount(before), Mount(stopped)); Assert.Equal(Mount(before), Mount(after));
        Assert.True(before.GetProperty("state").GetProperty("Running").GetBoolean());
        Assert.False(stopped.GetProperty("state").GetProperty("Running").GetBoolean());
        Assert.Equal(137, stopped.GetProperty("state").GetProperty("ExitCode").GetInt32());
        Assert.True(after.GetProperty("state").GetProperty("Running").GetBoolean());
    }
    public static void RetainedRoute(JsonElement before, JsonElement during, JsonElement after, string networkName, string networkId, string targetAlias, int internalPort)
    {
        foreach (var field in new[] { "id", "image", "bindings", "ports", "restartCount", "entrypoint", "command" })
        {
            Assert.Equal(before.GetProperty(field).GetRawText(), during.GetProperty(field).GetRawText());
            Assert.Equal(before.GetProperty(field).GetRawText(), after.GetProperty(field).GetRawText());
        }
        Assert.Equal(new[] { "socat" }, before.GetProperty("entrypoint").EnumerateArray().Select(v => v.GetString()));
        Assert.Equal(0, before.GetProperty("restartCount").GetInt32());
        Assert.Equal("", Assert.Single(before.GetProperty("bindings").GetProperty($"{internalPort}/tcp").EnumerateArray()).GetProperty("HostPort").GetString());
        Assert.Equal(new[] { "-d", "-d", $"tcp-listen:{internalPort},fork,reuseaddr", $"tcp-connect:{targetAlias}:{internalPort},connect-timeout=1" }, before.GetProperty("command").EnumerateArray().Select(v => v.GetString()));
        foreach (var observed in new[] { before, during, after })
        {
            Assert.True(observed.GetProperty("state").GetProperty("Running").GetBoolean());
            Assert.Equal(before.GetProperty("state").GetProperty("StartedAt").GetString(), observed.GetProperty("state").GetProperty("StartedAt").GetString());
            Assert.Equal(networkId, observed.GetProperty("networks").GetProperty(networkName).GetProperty("NetworkID").GetString());
        }
    }
    public static void DatabaseAlias(JsonElement observed, string networkName, string networkId, string alias)
    {
        var network = observed.GetProperty("networks").GetProperty(networkName);
        Assert.Equal(networkId, network.GetProperty("NetworkID").GetString());
        Assert.Contains(alias, network.GetProperty("Aliases").EnumerateArray().Select(v => v.GetString()));
    }
    public static void AssertCrashFrame(SortedDictionary<string, string[]> before, SortedDictionary<string, string[]> after)
    {
        var changed = before.Keys.Union(after.Keys).Where(key => !before.TryGetValue(key, out var prior) ||
            !after.TryGetValue(key, out var current) || !prior.SequenceEqual(current, StringComparer.Ordinal)).ToArray();
        if (changed.Length != 0)
            TestContext.Current.TestOutputHelper!.WriteLine("P04_FRAME_DIFFERENCE=" + JsonSerializer.Serialize(new
            {
                beforeDigest = ProviderNativeFaultCertification.Digest(before), afterDigest = ProviderNativeFaultCertification.Digest(after),
                components = changed.Select(key => new { key, before = before.GetValueOrDefault(key), after = after.GetValueOrDefault(key) })
            }, Json));
        ProviderNativeFaultCertification.EqualFrame(before, after);
    }
    public static Exception Transport(Exception error)
    {
        var pending = new Stack<Exception>(); pending.Push(error); Exception? found = null;
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            Assert.False(current is TimeoutException or OperationCanceledException, "[P04.NativeTransport] Timeout/cancellation is not crash evidence.");
            if (current is SocketException socket)
            { Assert.NotEqual(SocketError.TimedOut, socket.SocketErrorCode); found ??= current; }
            else if (current is IOException) found ??= current;
            if (current is AggregateException aggregate) foreach (var inner in aggregate.InnerExceptions) pending.Push(inner);
            else if (current.InnerException is not null) pending.Push(current.InnerException);
        }
        Assert.NotNull(found); return found;
    }
    public static void Emit(object value) => TestContext.Current.TestOutputHelper!.WriteLine("P04_RESULT=" + JsonSerializer.Serialize(value, Json));
}
