using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Primitives;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Dag;
using OrcaCore.Hosting.Tests;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    public static async Task ConcurrentCreationAsync(Func<IServiceCollection> provider, bool differentInput,
        bool secondWins, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        token = deadline.Token;
        var workflow = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).End(value => value.Value).Build();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        graph.Node(DagNodeId.Create("root"), workflow.Reference).MapInput(_ => 7);
        var plan = graph.Build();
        var key = StartIdempotencyKey.Create("creation-race-" + Guid.NewGuid().ToString("N"));
        var values = new[] { 17, differentInput ? 18 : 17 };
        var winningIndex = secondWins ? 1 : 0;
        var losingIndex = 1 - winningIndex;
        var probes = new[] { new CreationRaceProbe(), new CreationRaceProbe() };
        Guid winningId;
        Guid losingId;
        byte[] winningCheckpoint;
        string winningFingerprint = Fingerprint(values[winningIndex]);

        async Task InitializeProviderOnlyAsync(IHost host)
        {
            // Initialize real schemas without starting ready/child/continuation pumps.
            foreach (var service in host.Services.GetServices<IHostedService>().Where(service =>
                         service.GetType().Assembly.GetName().Name!.StartsWith("OrcaCore.Providers.", StringComparison.Ordinal)))
                await service.StartAsync(token);
        }

        static string Fingerprint(int value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

        void AssertConflict(DagStartResult result, int attempted)
        {
            var error = result.Should().BeOfType<DagStartResult.Conflict>().Which.Error;
            error.Key.Should().Be(key);
            error.ExistingDefinitionId.Should().Be(plan.DefinitionId);
            error.ExistingDefinitionVersion.Should().Be(plan.DefinitionVersion);
            error.ExistingDefinitionFingerprint.Should().Be(plan.DefinitionFingerprint);
            error.AttemptedDefinitionId.Should().Be(plan.DefinitionId);
            error.AttemptedDefinitionVersion.Should().Be(plan.DefinitionVersion);
            error.AttemptedDefinitionFingerprint.Should().Be(plan.DefinitionFingerprint);
            error.ExistingInputFingerprint.Value.Should().Be(winningFingerprint);
            error.AttemptedInputFingerprint.Value.Should().Be(Fingerprint(attempted));
        }

        using (var first = FacadeHost(provider(), probes[0], workflow))
        using (var second = FacadeHost(provider(), probes[1], workflow))
        {
            await InitializeProviderOnlyAsync(first);
            await InitializeProviderOnlyAsync(second);
            var definitions = new[]
            {
                first.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow(),
                second.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow()
            };
            var starts = new[]
            {
                definitions[0].StartOrGetAsync(values[0], key, token).AsTask(),
                definitions[1].StartOrGetAsync(values[1], key, token).AsTask()
            };
            try
            {
                var attempts = await Task.WhenAll(probes.Select(probe => probe.Candidate.Task)).WaitAsync(token);
                winningId = attempts[winningIndex].DagRun!.Checkpoint.RunId;
                losingId = attempts[losingIndex].DagRun!.Checkpoint.RunId;
                losingId.Should().NotBe(winningId);
                foreach (var probe in probes) probe.KeyObservations.Should().Equal(new Guid?[] { null });
                for (var index = 0; index < attempts.Length; index++)
                {
                    var attempted = attempts[index];
                    attempted.ExpectedVersion.Should().Be(StreamVersion.Empty);
                    var proposed = Snapshot(attempted);
                    proposed.StartKey.Value.Should().Be(key.Value);
                    proposed.RunInput.Bytes.Should().Equal(JsonSerializer.SerializeToUtf8Bytes(values[index]));
                    proposed.RunInput.Fingerprint.Should().Be(Fingerprint(values[index]));
                    var prefix = probes[index].Trace.TakeWhile(read => read.Kind != "candidate").ToArray();
                    prefix.Should().Contain(read => read.Kind == "key" && read.Key == key.Value && read.Exists == false);
                    prefix.Should().Contain(read => read.Kind == "checkpoint" && read.RunId == proposed.RunId && read.Exists == false);
                    (await probes[0].Inner.LoadDagRunCheckpointAsync(attempted.StreamId, token)).HasValue.Should().BeFalse();
                }
                (await probes[0].Inner.GetDagRunByStartKeyAsync(new(key.Value), token)).HasValue.Should().BeFalse();
                probes[winningIndex].Proceed.TrySetResult();
                var accepted = (await starts[winningIndex]).Should().BeOfType<DagStartResult.Accepted>().Which;
                accepted.WasExisting.Should().BeFalse();
                accepted.Handle.RunId.Value.Should().Be(winningId);
                probes[winningIndex].NativeSucceeded.Should().BeTrue();
                var independent = probes[losingIndex].Inner;
                var before = (await independent.LoadDagRunCheckpointAsync(WorkflowStreamId.ForDagRun(winningId), token)).Value;
                winningCheckpoint = before.Payload.ToArray();
                before.StreamVersion.Should().Be(new StreamVersion(1));
                var authoritative = await FacadeReadAsync(independent, winningId, token);
                authoritative.RunInput.Bytes.Should().Equal(JsonSerializer.SerializeToUtf8Bytes(values[winningIndex]));
                authoritative.RunInput.Fingerprint.Should().Be(winningFingerprint);
                authoritative.Nodes.Should().ContainSingle(node => node.State == DagNodeStateV1.Ready && node.ChildInstanceId == null);
                var beforeTail = await independent.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(winningId), StreamVersion.Empty, token);
                beforeTail.Should().ContainSingle().Which.Kind.Should().Be(DagRunRecordKindV1.Created);
                probes[losingIndex].Proceed.TrySetResult();
                var losing = await starts[losingIndex];
                probes[losingIndex].NativeSucceeded.Should().BeFalse();
                probes[losingIndex].NativeError.Should().StartWith("DAG_START_KEY_CONFLICT:");
                probes[winningIndex].KeyObservations.Should().Equal(new Guid?[] { null });
                probes[losingIndex].KeyObservations.Should().Equal(new Guid?[] { null, winningId });
                foreach (var probe in probes)
                {
                    probe.Trace.Count(read => read.Kind == "candidate").Should().Be(1);
                    probe.Trace.Count(read => read.Kind == "append-forward").Should().Be(1);
                    probe.Trace.Count(read => read.Kind == "append-result").Should().Be(1);
                }
                var recovery = probes[losingIndex].Trace.SkipWhile(read => read.Kind != "append-result").Skip(1).ToArray();
                recovery.Should().Contain(read => read.Kind == "key" && read.Key == key.Value && read.RunId == winningId && read.Exists == true);
                var afterKey = recovery.SkipWhile(read => read.Kind != "key").Skip(1).ToArray();
                afterKey.Should().Contain(read => read.Kind == "checkpoint" && read.RunId == winningId && read.Exists == true &&
                    read.Version == 1 && read.Digest == Convert.ToHexString(SHA256.HashData(winningCheckpoint)));
                if (differentInput) AssertConflict(losing, values[losingIndex]);
                else
                {
                    var existing = losing.Should().BeOfType<DagStartResult.Accepted>().Which;
                    existing.WasExisting.Should().BeTrue();
                    existing.Handle.RunId.Value.Should().Be(winningId);
                }
                var owner = (await independent.GetDagRunByStartKeyAsync(new(key.Value), token)).Value;
                owner.RunId.Should().Be(winningId);
                (await independent.LoadDagRunCheckpointAsync(WorkflowStreamId.ForDagRun(winningId), token)).Value.Payload
                    .Should().Equal(winningCheckpoint);
                (await independent.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(winningId), StreamVersion.Empty, token))
                    .Should().BeEquivalentTo(beforeTail, options => options.WithStrictOrdering());
                (await independent.LoadDagRunCheckpointAsync(WorkflowStreamId.ForDagRun(losingId), token)).HasValue.Should().BeFalse();
                (await independent.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(losingId), StreamVersion.Empty, token)).Should().BeEmpty();
                var outbox = second.Services.GetRequiredService<IWorkflowOutboxStore>();
                var notices = await outbox.ClaimAsync(new OutboxClaimRequest(100, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30))
                {
                    KindSelector = OutboxKindSelector.Including("dag-run-ready-v1", "dag-child-start-v1", "dag-child-cancel-v1", "dag-child-join-v1")
                }, token);
                var notice = notices.Should().ContainSingle().Which;
                notice.Kind.Should().Be("dag-run-ready-v1");
                notice.DagRunOwner.Should().Be(winningId);
                notice.RecipientHostId.Should().BeNull();
                notice.DagRunSubscriptionId.Should().BeNull();
                var expectedPayload = Encoding.UTF8.GetBytes($"{{\"runId\":\"{winningId:D}\",\"version\":1,\"subscriptionId\":null}}");
                notice.Payload.Should().Equal(expectedPayload);
                var noticeKey = $"dag-notice-v1\n{winningId:D}\n1\nprogression\n";
                notice.OutboxRecordId.Value.Should().Be(Guid.ParseExact(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(noticeKey)))[..32], "N"));
                (await outbox.MarkAsync(notice.OutboxRecordId, notice.DispatchAttempt, OutboxRecordState.Dispatched, token)).Should().BeTrue();
                // Neither proposed child stream has been started by these schema-only roots.
                foreach (var id in new[] { winningId, losingId })
                {
                    var childIdentity = Guid.ParseExact(Convert.ToHexString(SHA256.HashData(
                        Encoding.UTF8.GetBytes($"orcacore-dag-child-v1\n{id:D}\n0\n")))[..32], "N");
                    (await independent.LoadTailAsync(new(InstanceId.Parse(childIdentity.ToString("D"))), StreamVersion.Empty, token)).Should().BeEmpty();
                }
            }
            finally
            {
                foreach (var probe in probes) probe.Proceed.TrySetResult();
                // Both results are observed above on a passing path. Drain cleanup
                // without replacing the primary assertion when a control fails.
                try { await Task.WhenAll(starts).WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None); }
                catch (Exception) { }
            }
        }

        var coldAppends = new List<ProviderCommitBatch>();
        var coldProbe = new DagEventStoreProbe { BeforeAppend = batch => coldAppends.Add(batch) };
        using var cold = FacadeHost(provider(), coldProbe, workflow);
        await InitializeProviderOnlyAsync(cold);
        var coldDefinition = cold.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        var replay = (await coldDefinition.StartOrGetAsync(values[winningIndex], key, token)).Should().BeOfType<DagStartResult.Accepted>().Which;
        replay.WasExisting.Should().BeTrue();
        replay.Handle.RunId.Value.Should().Be(winningId);
        if (differentInput) AssertConflict(await coldDefinition.StartOrGetAsync(values[losingIndex], key, token), values[losingIndex]);
        (await coldDefinition.GetRunAsync(replay.Handle.RunId, token)).RunId.Value.Should().Be(winningId);
        var coldStore = cold.Services.GetRequiredService<IWorkflowEventStore>();
        (await coldStore.GetDagRunByStartKeyAsync(new(key.Value), token)).Value.RunId.Should().Be(winningId);
        var afterCold = (await coldStore.LoadDagRunCheckpointAsync(WorkflowStreamId.ForDagRun(winningId), token)).Value;
        afterCold.StreamVersion.Should().Be(new StreamVersion(1));
        afterCold.Payload.Should().Equal(winningCheckpoint);
        coldAppends.Should().BeEmpty("reopen and both replay variants perform no append");
        (await coldStore.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(losingId), StreamVersion.Empty, token)).Should().BeEmpty();
        (await cold.Services.GetRequiredService<IWorkflowOutboxStore>().ClaimAsync(
            new OutboxClaimRequest(100, DateTimeOffset.UtcNow, TimeSpan.FromSeconds(30))
            { KindSelector = OutboxKindSelector.Including("dag-run-ready-v1", "dag-child-start-v1", "dag-child-cancel-v1", "dag-child-join-v1") }, token)).Should().BeEmpty();
        TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
        {
            differentInput, secondWins, winningId, losingId, winningFingerprint,
            checkpointSha256 = Convert.ToHexString(SHA256.HashData(winningCheckpoint)),
            nativeAppendSuccess = probes.Select(probe => probe.NativeSucceeded),
            nativeAppendError = probes.Select(probe => probe.NativeError),
            keyObservations = probes.Select(probe => probe.KeyObservations),
            callerTrace = probes.Select(probe => probe.Trace),
            nativeStoreType = coldProbe.Inner.GetType().FullName
        }));
    }

    private sealed record CreationRead(string Kind, Guid? RunId, string? Key = null,
        bool? Exists = null, long? Version = null, string? Digest = null, bool? Succeeded = null);

    private sealed class CreationRaceProbe : DagEventStoreProbe, IWorkflowEventStore
    {
        internal TaskCompletionSource<ProviderCommitBatch> Candidate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Proceed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<CreationRead> Trace { get; } = [];
        internal IEnumerable<Guid?> KeyObservations => Trace.Where(read => read.Kind == "key").Select(read => read.RunId);
        internal bool? NativeSucceeded { get; private set; }
        internal string? NativeError { get; private set; }

        async Task<Option<DagRunDiscoveryV1>> IWorkflowEventStore.GetDagRunByStartKeyAsync(DagRunStartKeyV1 key, CancellationToken token)
        {
            var result = await Inner.GetDagRunByStartKeyAsync(key, token);
            Trace.Add(new("key", result.HasValue ? result.Value.RunId : null, Key: key.Value, Exists: result.HasValue));
            return result;
        }

        async Task<Option<DagRunCheckpointV1>> IWorkflowEventStore.LoadDagRunCheckpointAsync(WorkflowStreamId id, CancellationToken token)
        {
            var result = await base.LoadDagRunCheckpointAsync(id, token);
            Trace.Add(new("checkpoint", id.DagRunId, Exists: result.HasValue,
                Version: result.HasValue ? result.Value.StreamVersion.Value : null,
                Digest: result.HasValue ? Convert.ToHexString(SHA256.HashData(result.Value.Payload)) : null));
            return result;
        }

        public override async Task<Result<AppendEventsResult>> AppendAsync(ProviderCommitBatch batch, CancellationToken token)
        {
            var creation = batch.DagRun?.Records.Any(record => record.Kind == DagRunRecordKindV1.Created) == true;
            if (creation)
            {
                Trace.Add(new("candidate", batch.DagRun!.Checkpoint.RunId));
                Candidate.TrySetResult(batch);
                await Proceed.Task.WaitAsync(token);
                Trace.Add(new("append-forward", batch.DagRun.Checkpoint.RunId));
            }
            var result = await base.AppendAsync(batch, token);
            if (creation)
            {
                NativeSucceeded = result.IsSuccess;
                NativeError = result.IsFailure ? result.Error.Message : null;
                Trace.Add(new("append-result", batch.DagRun!.Checkpoint.RunId, Succeeded: result.IsSuccess));
            }
            return result;
        }
    }
}
