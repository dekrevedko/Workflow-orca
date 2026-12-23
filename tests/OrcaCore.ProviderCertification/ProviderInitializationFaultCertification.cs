using System.Data;
using System.Data.Common;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using OrcaCore.Hosting;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static class ProviderInitializationFaultCertification
{
    public sealed class HostRoot : IAsyncDisposable
    {
        private readonly IHost host;
        private bool disposed;
        public bool Ready { get; private set; }
        public IServiceProvider Services => host.Services;
        public HostRoot(Action<IServiceCollection> provider, Action<OrcaCoreDurableEngineBuilder>? configure = null)
        {
            var application = Host.CreateApplicationBuilder();
            application.Logging.ClearProviders();
            application.Services.Configure<HostOptions>(o => o.ServicesStartConcurrently = false);
            provider(application.Services);
            var engine = application.Services.AddOrcaCoreDurableEngine(new()
            {
                StructuredExecution = new() { MaxConcurrentExecutionPathsPerInstance = 1, StepThrottles = [] },
                ResourcePools = new() { PartitionId = ResourceGovernancePartitionId.Create(ProviderResponseFaultCertification.SeedPartition), Pools = [] }
            });
            configure?.Invoke(engine);
            host = application.Build();
            host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.Register(() => Ready = true);
        }
        public Task StartAsync(CancellationToken token) => host.StartAsync(token);
        public async ValueTask DisposeAsync()
        {
            if (disposed) return;
            disposed = true;
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try { await host.StopAsync(cleanup.Token); }
            finally
            {
                if (host is IAsyncDisposable asyncHost) await asyncHost.DisposeAsync();
                else host.Dispose();
            }
        }
    }

    public static async Task BadDigestAsync(Func<IServiceCollection> create, Func<Task<SortedDictionary<string, string[]>>> frame,
        Func<string, CancellationToken, Task> setDigest, Func<OutboxWrite, Task> seedControl,
        string expectedDigest, string diagnostic, bool sqlServer, CancellationToken token)
    {
        var effects = 0;
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(v => { Interlocked.Increment(ref effects); return v; }).End(v => v.Value + 1).Build();
        var key = StartIdempotencyKey.Create("P03-" + Guid.NewGuid().ToString("N"));
        var seed = await ProviderResponseFaultCertification.SeedPendingStartAsync(create, definition, 41, key, token);
        Assert.Equal(0, effects);
        Assert.Null(seed.Checkpoint);
        var start = Assert.IsType<WorkflowStartedEvent>(Assert.Single(seed.Events));
        var continuation = Assert.Single(seed.OutboxRecords, w => w.Kind == OutboxKinds.Continue);
        Assert.Equal(OutboxKinds.Continue, continuation.Kind);
        Assert.Equal(seed.StreamId.InstanceId, DurableContinuationSignal.Deserialize(continuation.Payload).InstanceId);
        await ProviderResponseFaultCertification.VerifyPendingStartAsync(create, seed, key, "41"u8.ToArray(), token);
        var before = await frame();
        AssertPendingSeed(before, continuation, sqlServer);
        await seedControl(continuation);
        ProviderNativeFaultCertification.EqualFrame(before, await frame());
        var badDigest = expectedDigest == new string('a', 64) ? new string('b', 64) : new string('a', 64);
        Assert.NotEqual(expectedDigest, badDigest);
        Exception? rejection = null;
        var rejectedReady = true; var effectsBeforeHealthy = -1;
        SortedDictionary<string, string[]>? rejected = null;
        try
        {
            await setDigest(badDigest, token);
            var corrupted = await frame();
            // Only the selected digest may change: journal identity/applied-at and every other row stay exact.
            var journal = sqlServer ? "orcacore_migrations" : "orcacore_schema_migrations";
            var restoredCopy = new SortedDictionary<string, string[]>(corrupted, StringComparer.Ordinal)
            { [journal] = corrupted[journal].Select(row => row.Replace(badDigest, expectedDigest, StringComparison.Ordinal)).ToArray() };
            ProviderNativeFaultCertification.EqualFrame(before, restoredCopy);
            await using (var failed = new HostRoot(s => Copy(create(), s), e => e.AddWorkflow(definition)))
            {
                rejection = await Record.ExceptionAsync(() => failed.StartAsync(token));
                rejectedReady = failed.Ready;
                Assert.True(rejection is InvalidOperationException && rejection.Message == diagnostic,
                    "[P03.DigestRejection] The actual provider must reject the changed migration content before readiness. Actual: " + rejection);
                Assert.False(failed.Ready); Assert.Equal(0, effects);
            }
            rejected = await frame();
            ProviderNativeFaultCertification.EqualFrame(corrupted, rejected);
            AssertPendingSeed(rejected, continuation, sqlServer);
            Assert.Equal(0, effects);
            effectsBeforeHealthy = effects;
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await setDigest(expectedDigest, cleanup.Token);
        }
        ProviderNativeFaultCertification.EqualFrame(before, await frame());
        await using var healthy = new HostRoot(s => Copy(create(), s), e => e.AddWorkflow(definition));
        await healthy.StartAsync(token);
        Assert.True(healthy.Ready);
        var store = healthy.Services.GetRequiredService<IWorkflowEventStore>();
        var outbox = healthy.Services.GetRequiredService<IWorkflowOutboxStore>();
        while (true)
        {
            var checkpoint = await store.LoadCheckpointAsync(seed.StreamId.InstanceId, token);
            var dispatch = await outbox.GetStateAsync(continuation.OutboxRecordId, token);
            if (checkpoint.HasValue && checkpoint.Value.Status == WorkflowInstanceStatus.Completed &&
                dispatch.HasValue && dispatch.Value == OutboxRecordState.Dispatched) break;
            await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, token);
        }
        Assert.Equal(1, effects);
        var facts = await store.LoadTailAsync(seed.StreamId, StreamVersion.Empty, token);
        Assert.Equal(start.EventId, Assert.Single(facts.OfType<WorkflowStartedEvent>()).EventId);
        Assert.Single(facts.OfType<WorkflowCompletedEvent>());
        var binding = (await healthy.Services.GetRequiredService<IWorkflowStartIdempotencyStore>().GetStartedAsync(key.Value, token)).Value;
        binding.Should().BeEquivalentTo(Assert.Single(seed.StartIdempotencyOperations));
        var finalOrigin = Assert.Single(facts.OfType<WorkflowStartedEvent>());
        Assert.Equal("41"u8.ToArray(), finalOrigin.InputPayload); Assert.Equal(start.InputFingerprint, finalOrigin.InputFingerprint);
        await healthy.DisposeAsync();
        var recovered = await frame();
        var finalContinuation = OutboxRow(recovered, continuation, sqlServer);
        Assert.Equal(continuation.Payload, (sqlServer ? finalContinuation.GetProperty("write").GetProperty("payload") : finalContinuation.GetProperty("payload")).GetBytesFromBase64());
        Assert.Equal(sqlServer ? "1" : "Dispatched", finalContinuation.GetProperty("state").ToString());
        Assert.Equal(1, sqlServer ? finalContinuation.GetProperty("write").GetProperty("dispatchAttempt").GetInt32() : finalContinuation.GetProperty("dispatch_attempt").GetInt32());
        Emit(new { schedule = "AlteredDigest", provider = sqlServer ? "SqlServer" : "PostgreSql", expectedDigest, badDigest,
            diagnostic = rejection!.Message, rejectedReady, effectsBeforeHealthy, recoveredReady = healthy.Ready, effects,
            instance = seed.StreamId.InstanceId.Value, key = key.Value, startEvent = start.EventId.Value,
            outbox = continuation, finalContinuation, seedOrigin = start, seedBinding = Assert.Single(seed.StartIdempotencyOperations),
            seed = before, rejected, recovered, finalFacts = facts.Select(f => f.GetType().Name), binding,
            seedControl = "native eligible continuation absent rejected, exact rollback restored" });
    }

    public static void AssertPendingSeed(SortedDictionary<string, string[]> frame, OutboxWrite write, bool sqlServer)
    {
        var root = OutboxRow(frame, write, sqlServer);
        var payload = sqlServer ? root.GetProperty("write").GetProperty("payload") : root.GetProperty("payload");
        Assert.Equal(write.Payload, payload.GetBytesFromBase64());
        Assert.Equal(OutboxKinds.Continue, sqlServer ? root.GetProperty("write").GetProperty("kind").GetString() : root.GetProperty("kind").GetString());
        if (sqlServer) Assert.Equal((int)OutboxRecordState.Pending, root.GetProperty("state").GetInt32());
        else Assert.Equal("Pending", root.GetProperty("state").GetString());
        Assert.Equal(0, sqlServer ? root.GetProperty("write").GetProperty("dispatchAttempt").GetInt32() : root.GetProperty("dispatch_attempt").GetInt32());
        Assert.Equal(JsonValueKind.Null, root.GetProperty(sqlServer ? "claimedUntil" : "claimed_until").ValueKind);
    }

    private static JsonElement OutboxRow(SortedDictionary<string, string[]> frame, OutboxWrite write, bool sqlServer)
    {
        var rows = frame[sqlServer ? "orcacore_workflow_records" : "orcacore_outbox"];
        var matches = rows.Select(r => JsonSerializer.Deserialize<JsonElement>(r)).Where(r => sqlServer
            ? r.GetProperty("family").GetString() == "outbox" && r.GetProperty("record_id").GetGuid() == write.OutboxRecordId.Value
            : r.GetProperty("outbox_record_id").GetGuid() == write.OutboxRecordId.Value).ToArray();
        Assert.True(matches.Length == 1, "[P03.EligibleSeed] The original native continuation must exist exactly once.");
        var row = matches.Single();
        if (!sqlServer) return row;
        var payload = JsonSerializer.Deserialize<JsonElement>(row.GetProperty("payload_json").GetString()!);
        var persisted = payload.GetProperty("write");
        Assert.Equal(write.OutboxRecordId.Value, persisted.GetProperty("outboxRecordId").GetGuid());
        Assert.Equal(write.OutboxRecordId.Value.ToString("D"), row.GetProperty("key_text").GetString());
        Assert.Equal(payload.GetProperty("state").GetInt32(), row.GetProperty("state").GetInt32());
        Assert.Equal(payload.GetProperty("workerTurn").GetInt64(), row.GetProperty("worker_turn").GetInt64());
        Assert.Equal(persisted.GetProperty("dispatchAttempt").GetInt32(), row.GetProperty("attempt").GetInt32());
        Assert.Equal(persisted.GetProperty("kind").GetString(), row.GetProperty("lane").GetString());
        Assert.Equal(payload.GetProperty("instanceId").GetGuid(), row.GetProperty("instance_id").GetGuid());
        return payload;
    }

    public static async Task<object> ColdUsableAsync(Action<IServiceCollection> provider, CancellationToken token)
    {
        var effects = 0;
        using var startStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var releaseInit = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var actor = new AsyncLocal<string?>();
        var actors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var definition = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(v =>
            {
                actors.Enqueue(actor.Value ?? "Hosted");
                if (Interlocked.Increment(ref effects) == 1) entered.TrySetResult();
                releaseInit.Wait(startStop.Token);
                return v;
            }).End(v => v.Value + 1).Build();
        await using var host = new HostRoot(provider, e => e.AddWorkflow(definition));
        await host.StartAsync(token); Assert.True(host.Ready);
        var key = StartIdempotencyKey.Create("P03-cold-" + Guid.NewGuid().ToString("N"));
        var registered = host.Services.GetRequiredService<IWorkflowDefinitionRegistry>().Register(definition).GetHandleOrThrow();
        var pending = Task.Run(async () => { actor.Value = "Public"; return await registered.StartOrGetAsync(41, key, startStop.Token); }, token);
        object? initSpeculation = null;
        WorkflowStartedEvent? firstOrigin = null;
        try
        {
            await entered.Task.WaitAsync(token);
            var binding = (await host.Services.GetRequiredService<IWorkflowStartIdempotencyStore>().GetStartedAsync(key.Value, token)).Value;
            // Force a real second host to retry the key before the owner can
            // commit normalization. The busy reader must return the binding
            // without speculatively evaluating the selector a second time.
            await using var contender = new HostRoot(provider, e => e.AddWorkflow(definition));
            await contender.StartAsync(token);
            var duplicate = Assert.IsType<WorkflowStartResult<WorkflowInstanceHandle<int>>.Accepted>(
                await contender.Services.GetRequiredService<IWorkflowDefinitionRegistry>()
                    .GetRequiredHandle(definition.Reference).StartOrGetAsync(41, key, token));
            Assert.True(duplicate.WasExisting);
            Assert.Equal(binding.InstanceId, duplicate.Handle.InstanceId);
            var storeBefore = host.Services.GetRequiredService<IWorkflowEventStore>();
            var factsBefore = await storeBefore.LoadTailAsync(new(binding.InstanceId), StreamVersion.Empty, token);
            var originBefore = Assert.IsType<WorkflowStartedEvent>(Assert.Single(factsBefore));
            firstOrigin = originBefore;
            var checkpointAbsent = !(await storeBefore.LoadCheckpointAsync(binding.InstanceId, token)).HasValue;
            Assert.True(checkpointAbsent);
            Assert.Contains(Assert.Single(actors), new[] { "Public", "Hosted" });
            Assert.Equal(1, effects);
            initSpeculation = new { secondHostReplayed = duplicate.WasExisting, evaluationsBeforeCommit = effects, actors = actors.Order().ToArray(), preCommitW = factsBefore.Count, checkpointAbsent, originBefore, binding };
        }
        catch
        {
            await startStop.CancelAsync(); releaseInit.Set();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try { await pending.WaitAsync(cleanup.Token); }
            catch (Exception error) { TestContext.Current.TestOutputHelper!.WriteLine("P03_INIT_CLEANUP=" + error.GetType().FullName); }
            throw;
        }
        finally { releaseInit.Set(); }
        var start = await pending;
        var output = await start.WaitForOutputAsync(token);
        Assert.Equal(42, output); Assert.Equal(1, effects);
        // The sole evaluation was held through the duplicate start. Stop/join
        // the old host before an independent terminal read and idempotent public retry.
        await host.DisposeAsync();
        await using var reader = new HostRoot(provider, e => e.AddWorkflow(definition));
        await reader.StartAsync(token); Assert.True(reader.Ready);
        var store = reader.Services.GetRequiredService<IWorkflowEventStore>();
        var facts = await store.LoadTailAsync(new(start.GetHandleOrThrow().InstanceId), StreamVersion.Empty, token);
        Assert.Single(facts.OfType<WorkflowStartedEvent>()); Assert.Single(facts.OfType<WorkflowCompletedEvent>());
        Assert.Single(facts.OfType<WorkflowTerminalEvent>());
        var origin = Assert.Single(facts.OfType<WorkflowStartedEvent>());
        Assert.Equal("41"u8.ToArray(), origin.InputPayload); Assert.Equal(key.Value, origin.IdempotencyKey);
        Assert.Equal(firstOrigin!.EventId, origin.EventId);
        var checkpoint = (await store.LoadCheckpointAsync(start.GetHandleOrThrow().InstanceId, token)).Value;
        Assert.Equal(WorkflowInstanceStatus.Completed, checkpoint.Status); Assert.Equal(facts.Count, checkpoint.StreamVersion.Value);
        Assert.Equal(1, effects);
        var repeat = Assert.IsType<WorkflowStartResult<WorkflowInstanceHandle<int>>.Accepted>(
            await reader.Services.GetRequiredService<IWorkflowDefinitionRegistry>().Register(definition).GetHandleOrThrow().StartOrGetAsync(41, key, token));
        Assert.True(repeat.WasExisting); Assert.Equal(start.GetHandleOrThrow().InstanceId, repeat.Handle.InstanceId);
        Assert.Equal(42, await repeat.WaitForOutputAsync(token)); Assert.Equal(1, effects);
        (await store.LoadTailAsync(new(repeat.Handle.InstanceId), StreamVersion.Empty, token)).Should().BeEquivalentTo(facts, o => o.WithStrictOrdering());
        return new { instance = start.GetHandleOrThrow().InstanceId.Value, key = key.Value, input = 41, output, effects,
            initSpeculation, evaluationsAfterTerminalRetry = effects, retryWasExisting = repeat.WasExisting,
            ready = host.Ready, coldReaderReady = reader.Ready, origin, version = checkpoint.StreamVersion.Value, status = checkpoint.Status.ToString(),
            finalFacts = facts.Select(f => f.GetType().Name) };
    }

    public static async Task<string[]> RowsAsync(DbConnection connection, string sql, string schema, CancellationToken token)
    {
        if (connection.State != ConnectionState.Open) await connection.OpenAsync(token);
        await using var command = connection.CreateCommand(); command.CommandText = sql;
        var parameter = command.CreateParameter(); parameter.ParameterName = "schema"; parameter.Value = schema; command.Parameters.Add(parameter);
        await using var reader = await command.ExecuteReaderAsync(token);
        var rows = new List<string>();
        while (await reader.ReadAsync(token))
        {
            var row = new SortedDictionary<string, object?>(StringComparer.Ordinal);
            for (var i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i) is string text
                    ? text == schema ? "namespace" : text.Replace("[" + schema + "]", "[namespace]", StringComparison.Ordinal).Replace(schema + ".", "namespace.", StringComparison.Ordinal) : reader.GetValue(i);
            rows.Add(JsonSerializer.Serialize(row));
        }
        return rows.Order(StringComparer.Ordinal).ToArray();
    }

    public static void SchemaEqual(SortedDictionary<string, string[]> expected, SortedDictionary<string, string[]> actual)
    {
        Assert.True(expected.Keys.SequenceEqual(actual.Keys) && expected.All(p => actual[p.Key].SequenceEqual(p.Value)),
            "[P03.SchemaComplete] The full native catalog must match its independently initialized reference.");
    }
    public static void Emit(object value) => TestContext.Current.TestOutputHelper!.WriteLine("P03_RESULT=" + JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    private static void Copy(IServiceCollection source, IServiceCollection target) { foreach (var descriptor in source) target.Add(descriptor); }
}
