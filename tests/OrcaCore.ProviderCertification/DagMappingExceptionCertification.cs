using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Dag;
using OrcaCore.Hosting.Tests;
using OrcaCore.TestSupport.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    public static async Task ClassifiesMapperFaultsAndHostStopAsync(Func<IServiceCollection> provider, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(120));
        token = timeout.Token;
        using var releaseOce = new ManualResetEventSlim();
        using var releaseOom = new ManualResetEventSlim();
        using var releaseRetry = new ManualResetEventSlim();
        using var releaseStopped = new ManualResetEventSlim();
        var oceEntered = NewSignal();
        var oomEntered = NewSignal();
        var retryEntered = NewSignal();
        var stoppedEntered = new TaskCompletionSource<Thread>(TaskCreationOptions.RunContinuationsAsynchronously);
        var oceCalls = 0;
        var oomCalls = 0;
        var stoppedCalls = 0;
        var sentinel = new OutOfMemoryException("synthetic mapper policy sentinel");
        var observer = new MapperPolicyLog(sentinel);
        var child = Workflow.Durable<int>(DefinitionId.New(), DefinitionVersion.Initial)
            .Init<int>(value => value).End(state => state.Value).Build();
        var graph = global::OrcaCore.Dag.Dag.Define<int>(DefinitionId.New(), DefinitionVersion.Initial);
        var node = graph.Node(DagNodeId.Create("mapped"), child.Reference).MapInput(input =>
        {
            if (input.RunInput == 0)
            {
                Interlocked.Increment(ref oceCalls);
                oceEntered.TrySetResult();
                releaseOce.Wait(token);
                throw new OperationCanceledException("mapper-thrown while host remains running");
            }
            if (input.RunInput == 1)
            {
                var attempt = Interlocked.Increment(ref oomCalls);
                if (attempt == 1)
                {
                    oomEntered.TrySetResult();
                    releaseOom.Wait(token);
                    throw sentinel;
                }
                retryEntered.TrySetResult();
                releaseRetry.Wait(token);
                return 31;
            }
            if (Interlocked.Increment(ref stoppedCalls) == 1)
            {
                stoppedEntered.TrySetResult(Thread.CurrentThread);
                releaseStopped.Wait(token);
            }
            return 32;
        });
        var plan = graph.Build();
        Guid oceId = default, oomId = default, stoppedId = default;
        static InstanceId ChildId(Guid run)
        {
            var recipe = $"orcacore-dag-child-v1\n{run:D}\n0\n";
            var hex = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(recipe)))[..32];
            if (hex.All(character => character == '0')) hex = hex[..31] + "1";
            return InstanceId.Parse(Guid.ParseExact(hex, "N").ToString("D"));
        }
        var oceTerminal = NewSignal();
        var oomTerminal = NewSignal();
        var stoppedTerminal = NewSignal();
        void Observe(ProviderCommitBatch batch)
        {
            foreach (var record in batch.DagRun?.Records ?? [])
            {
                if (record.Kind != DagRunRecordKindV1.Terminal) continue;
                if (record.RunId == oceId && record.State == DagRunStateV1.Failed) oceTerminal.TrySetResult();
                if (record.RunId == oomId && record.State == DagRunStateV1.Succeeded) oomTerminal.TrySetResult();
                if (record.RunId == stoppedId && record.State == DagRunStateV1.Succeeded) stoppedTerminal.TrySetResult();
            }
        }
        var schedulerProbe = new DagEventStoreProbe { AfterAppend = Observe };
        var workerProbe = new LimitProbe { AfterAppend = Observe };
        IServiceCollection SchedulerProvider(bool captureLog)
        {
            var services = provider();
            if (captureLog) { services.AddLogging(); services.AddSingleton<ILoggerProvider>(observer); }
            return services.AddSingleton<IWorkflowOutboxStore>(new FakeWorkflowEventStore());
        }
        using var first = FacadeHost(SchedulerProvider(true), schedulerProbe, child, dagLimit: 1);
        using var worker = FacadeHost(provider(), workerProbe, child, dagLimit: null);
        workerProbe.Inbox = worker.Services.GetRequiredService<IWorkflowInboxStore>();
        var definition = first.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
        await worker.StartAsync(token);
        await first.StartAsync(token);
        var firstRunning = true;
        try
        {
            var oce = (await definition.StartOrGetAsync(0,
                StartIdempotencyKey.Create("mapper-oce-" + Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
            oceId = oce.RunId.Value;
            await oceEntered.Task.WaitAsync(token);
            releaseOce.Set();
            await oceTerminal.Task.WaitAsync(token);
            var oceSnapshot = await oce.WaitForTerminalAsync(token);
            Assert.Equal(DagRunStatus.Failed, oceSnapshot.Status);
            Assert.Equal("DAG_INPUT_MAPPING_INVALID", oceSnapshot.Nodes[0].Failure!.Code);
            Assert.Null(oceSnapshot.Nodes[0].ChildInstanceId);
            Assert.Null(oceSnapshot.Nodes[0].MappedInputFingerprint);
            var oceTail = await workerProbe.Inner.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(oceId), StreamVersion.Empty, token);
            Assert.Equal(new[] { DagRunRecordKindV1.Created, DagRunRecordKindV1.MappingFailed, DagRunRecordKindV1.Terminal },
                oceTail.Select(record => record.Kind));
            Assert.Equal("DAG_INPUT_MAPPING_INVALID", Assert.Single(oceTail[1].ChangedNodes).FailureCode);
            Assert.Empty(await workerProbe.Inner.LoadTailAsync(new WorkflowStreamId(ChildId(oceId)), StreamVersion.Empty, token));
            Assert.Equal(1, Volatile.Read(ref oceCalls));

            var oom = (await definition.StartOrGetAsync(1,
                StartIdempotencyKey.Create("mapper-oom-" + Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
            oomId = oom.RunId.Value;
            observer.Target = oomId;
            await oomEntered.Task.WaitAsync(token);
            releaseOom.Set();
            Assert.Same(sentinel, await observer.Warning.Task.WaitAsync(token));
            await retryEntered.Task.WaitAsync(token);
            var oomBefore = await workerProbe.Inner.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(oomId), StreamVersion.Empty, token);
            Assert.Equal(DagRunRecordKindV1.Created, Assert.Single(oomBefore).Kind);
            Assert.Empty(await workerProbe.Inner.LoadTailAsync(new WorkflowStreamId(ChildId(oomId)), StreamVersion.Empty, token));
            var oomReady = await FacadeReadAsync(workerProbe.Inner, oomId, token);
            Assert.Equal(DagRunStateV1.Running, oomReady.State);
            Assert.Equal(DagNodeStateV1.Ready, oomReady.Nodes[0].State);
            Assert.Null(oomReady.Nodes[0].Input);
            Assert.Null(oomReady.Nodes[0].ChildInstanceId);
            Assert.Equal(2, Volatile.Read(ref oomCalls));
            releaseRetry.Set();
            await oomTerminal.Task.WaitAsync(token);
            Assert.Equal(DagRunStatus.Succeeded, (await oom.WaitForTerminalAsync(token)).Status);
            Assert.Equal(new DagNodeOutputResult<int>.Available(31), await oom.GetOutputAsync(node, token));
            var oomAfter = await workerProbe.Inner.LoadDagRunTailAsync(WorkflowStreamId.ForDagRun(oomId), StreamVersion.Empty, token);
            Assert.DoesNotContain(oomAfter, record => record.Kind == DagRunRecordKindV1.MappingFailed);
            var oomAdmission = Assert.Single(oomAfter, record => record.Kind == DagRunRecordKindV1.InputAdmitted);
            Assert.Equal("31"u8.ToArray(), Assert.Single(oomAdmission.ChangedNodes).InputWrite!.Bytes);
            var oomChild = (await oom.GetSnapshotAsync(token)).Nodes[0].ChildInstanceId!;
            var oomChildTail = await workerProbe.Inner.LoadTailAsync(new WorkflowStreamId(oomChild), StreamVersion.Empty, token);
            Assert.Equal("31"u8.ToArray(), Assert.Single(oomChildTail.OfType<WorkflowStartedEvent>()).InputPayload);
            Assert.Equal(2, Volatile.Read(ref oomCalls));

            var interrupted = (await definition.StartOrGetAsync(2,
                StartIdempotencyKey.Create("mapper-stop-" + Guid.NewGuid().ToString("N")), token)).GetHandleOrThrow();
            stoppedId = interrupted.RunId.Value;
            var stoppedThread = await stoppedEntered.Task.WaitAsync(token);
            var stream = WorkflowStreamId.ForDagRun(stoppedId);
            var beforeStop = await workerProbe.Inner.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
            Assert.Equal(DagRunRecordKindV1.Created, Assert.Single(beforeStop).Kind);
            Assert.Empty(await workerProbe.Inner.LoadTailAsync(new WorkflowStreamId(ChildId(stoppedId)), StreamVersion.Empty, token));
            await StopFacadeHost(first);
            firstRunning = false;
            Assert.True(stoppedThread.IsAlive);
            var stoppedReady = await FacadeReadAsync(workerProbe.Inner, stoppedId, token);
            Assert.Equal(DagRunStateV1.Running, stoppedReady.State);
            Assert.Equal(DagNodeStateV1.Ready, stoppedReady.Nodes[0].State);
            Assert.Null(stoppedReady.Nodes[0].Input);
            Assert.Null(stoppedReady.Nodes[0].ChildInstanceId);
            releaseStopped.Set();
            Assert.True(stoppedThread.Join(TimeSpan.FromSeconds(15)), "the blocked physical mapper exits after the host has stopped");
            var afterStop = await workerProbe.Inner.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
            Assert.Equal(JsonSerializer.Serialize(beforeStop, Json), JsonSerializer.Serialize(afterStop, Json));
            using var replacement = FacadeHost(SchedulerProvider(false), child: child, dagLimit: 1);
            var replacementDefinition = replacement.Services.GetRequiredService<IDagDefinitionRegistry>().Register(plan).GetHandleOrThrow();
            await replacement.StartAsync(token);
            try
            {
                var recovered = await replacementDefinition.GetRunAsync(interrupted.RunId, token);
                await stoppedTerminal.Task.WaitAsync(token);
                Assert.Equal(DagRunStatus.Succeeded, (await recovered.WaitForTerminalAsync(token)).Status);
                Assert.Equal(new DagNodeOutputResult<int>.Available(32), await recovered.GetOutputAsync(node, token));
                var final = await workerProbe.Inner.LoadDagRunTailAsync(stream, StreamVersion.Empty, token);
                Assert.DoesNotContain(final, record => record.Kind == DagRunRecordKindV1.MappingFailed);
                var admission = Assert.Single(final, record => record.Kind == DagRunRecordKindV1.InputAdmitted);
                Assert.Equal("32"u8.ToArray(), Assert.Single(admission.ChangedNodes).InputWrite!.Bytes);
                var childId = (await recovered.GetSnapshotAsync(token)).Nodes[0].ChildInstanceId!;
                var childTail = await workerProbe.Inner.LoadTailAsync(new WorkflowStreamId(childId), StreamVersion.Empty, token);
                Assert.Equal("32"u8.ToArray(), Assert.Single(childTail.OfType<WorkflowStartedEvent>()).InputPayload);
                Assert.Equal(2, Volatile.Read(ref stoppedCalls));
            }
            finally { await StopFacadeHost(replacement); }
        }
        finally
        {
            releaseOce.Set(); releaseOom.Set(); releaseRetry.Set(); releaseStopped.Set();
            if (firstRunning) await StopFacadeHost(first);
            await StopFacadeHost(worker);
        }
    }

    private sealed class MapperPolicyLog(OutOfMemoryException sentinel) : ILoggerProvider
    {
        internal OutOfMemoryException Sentinel => sentinel;
        internal Guid Target { get; set; }
        internal TaskCompletionSource<Exception> Warning { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ILogger CreateLogger(string categoryName) => new MapperPolicyLogger(this, categoryName);
        public void Dispose() { }

        private sealed class MapperPolicyLogger(MapperPolicyLog owner, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;
            public void Log<TState>(LogLevel level, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (level != LogLevel.Warning || category != "OrcaCore.Dag.Hosting.DagCoordinator" ||
                    !ReferenceEquals(exception, owner.Sentinel) ||
                    state is not IEnumerable<KeyValuePair<string, object?>> values) return;
                if (values.Any(item => item.Key == "RunId" && Equals(item.Value, owner.Target)))
                    owner.Warning.TrySetResult(exception!);
            }
        }
    }
}
