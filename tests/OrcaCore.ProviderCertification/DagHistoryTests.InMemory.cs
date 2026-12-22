using System.Collections;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag.Internal;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    public sealed partial class DagHistoryTests
    {
        private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Instance;

#if !ORCACORE_DAG_MAINTENANCE
        [Fact]
        public void OrdinaryProviderDoesNotContainMaintenance()
        {
            var assembly = typeof(OrcaCoreInMemoryProviderServiceCollectionExtensions).Assembly;
            var type = assembly.GetType("OrcaCore.Providers.InMemory.InMemoryWorkflowProvider", true)!;
            Assert.Null(type.GetMethod("VerifyDagHistory", Private));
            Assert.Null(type.GetMethod("CaptureDagVerificationImage", Private));
            Assert.Null(type.GetMethod("ApplyDagRepair", Private));
            Assert.Null(type.GetMethod("RecordDispatchEvidence", Private));
            Assert.DoesNotContain(type.GetFields(Private), field => field.FieldType == typeof(List<OutboxWrite>));
            Assert.Null(assembly.GetType("OrcaCore.Abstractions.Providers.Dag.Internal.DagRunRepairRules"));
            Assert.Null(assembly.GetType(typeof(DagRunHistoryVerifier).FullName!));
            Assert.Null(assembly.EntryPoint);
        }

        [Fact]
        public async Task OrdinaryDispatcherAcknowledgesWithoutCopyingPayloads()
        {
            var token = TestContext.Current.CancellationToken;
            await using var storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
            var dispatcher = storage.GetRequiredService<IMessageDispatcher>();
            var write = new OutboxWrite(OutboxRecordId.New(), "workflow.completed", new byte[4096]);
            Assert.Equal(DispatchResult.Success, await dispatcher.DispatchAsync(write, token));

            // Sample only synchronous dispatch. Awaiting here would make per-thread accounting unreliable.
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1024; i++)
                Assert.True(dispatcher.DispatchAsync(write, token).IsCompletedSuccessfully);
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated < 1024L * write.Payload.Length, $"Dispatcher allocated {allocated} bytes.");
        }
#else
        [Fact]
        public async Task DispatchEvidenceIsDetachedAndInterveningDispatchInvalidatesRepair()
        {
            var token = TestContext.Current.CancellationToken;
            await using var storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
            var dispatcher = storage.GetRequiredService<IMessageDispatcher>();
            var store = storage.GetRequiredService<IWorkflowEventStore>();
            var create = Creation(Initial());
            var id = create.StreamId.DagRunId!.Value;
            await Commit(store, create, token);
            var write = new OutboxWrite(OutboxRecordId.New(), "workflow.completed", [7]);
            Assert.Equal(DispatchResult.Success, await dispatcher.DispatchAsync(write, token));
            var image = Capture(store, id);
            write.Payload[0] = 8;
            Assert.Equal(DagVerificationStatus.Verified, Inspect(store, id, image).Status);

            Damage(Run(store, id));
            var dry = Inspect(store, id, image);
            Assert.Equal(DagVerificationStatus.ProjectionMismatch, dry.Status);
            Assert.Equal(DispatchResult.Success, await dispatcher.DispatchAsync(write, token));
            Assert.Equal("image-mismatch", Apply(store, id, image, dry.Plan).Reason);
            Assert.Empty(Get<DagRunCheckpointV1>(Run(store, id), "Checkpoint").Payload);
        }

        [Fact]
        public async Task ExhaustedDispatchEvidenceNeverCertifiesATruncatedImage()
        {
            var token = TestContext.Current.CancellationToken;
            await using var storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
            var dispatcher = storage.GetRequiredService<IMessageDispatcher>();
            var store = storage.GetRequiredService<IWorkflowEventStore>();
            var create = Creation(Initial());
            var id = create.StreamId.DagRunId!.Value;
            await Commit(store, create, token);
            var image = Capture(store, id);
            // Put the development store at its verification bound without allocating the whole budget.
            store.GetType().GetField("remainingDispatchBytes", Private)!.SetValue(store, 0L);
            var write = new OutboxWrite(OutboxRecordId.New(), "workflow.completed", [7]);
            Assert.Equal(DispatchResult.Success, await dispatcher.DispatchAsync(write, token));
            Assert.Equal(DispatchResult.Success, await dispatcher.DispatchAsync(write, token));
            Assert.Empty((List<OutboxWrite>)store.GetType().GetField("dispatched", Private)!.GetValue(store)!);
            Assert.Equal("verification-limit", Inspect(store, id, image).Reason);
            var failure = Assert.Throws<TargetInvocationException>(() => Capture(store, id));
            Assert.Contains("verification-limit", Assert.IsType<InvalidDataException>(failure.InnerException).Message);
        }

        [Theory]
        [InlineData(true, false, "checkpoint")]
        [InlineData(false, true, "nodes")]
        [InlineData(true, true, "checkpoint-and-nodes")]
        [Trait("AC", "AC-680")]
        public async Task DryRunOnlyComparesCurrentMaterialization(bool checkpoint, bool nodes, string reason)
        {
            var token = TestContext.Current.CancellationToken;
            await using var storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
            var store = storage.GetRequiredService<IWorkflowEventStore>();
            var batches = History("success");
            foreach (var batch in batches) await Commit(store, batch, token);
            var stream = batches[0].StreamId;
            var id = stream.DagRunId!.Value;
            var image = Capture(store, id);
            var healthy = Inspect(store, id, image);
            var run = Run(store, id);
            var original = Get<DagRunCheckpointV1>(run, "Checkpoint");
            var snapshot = Get<DagRunSnapshotV1>(run, "Snapshot");
            var damaged = checkpoint ? original with { Payload = [] } : original;
            Set(run, "Checkpoint", damaged);
            var projection = nodes ? snapshot with
            {
                Nodes = [snapshot.Nodes[0] with { Output = null }, snapshot.Nodes[1]]
            } : snapshot;
            Set(run, "Snapshot", projection);
            var pending = Outbox(store).ToArray();
            var tail = Get<List<DagRunRecordV1>>(run, "NewRecords").ToArray();
            if (checkpoint)
                await Assert.ThrowsAsync<InvalidDataException>(() => store.LoadDagRunCheckpointAsync(stream, token));
            else
                Assert.Equal(original.Payload, (await store.LoadDagRunCheckpointAsync(stream, token)).Value.Payload);

            var dry = Inspect(store, id, image);
            Assert.Equal(DagVerificationStatus.ProjectionMismatch, dry.Status);
            Assert.Equal(reason, dry.Reason);
            Assert.NotNull(dry.Plan);
            Assert.NotEqual(healthy.Plan, dry.Plan);
            Assert.Equal(dry, Inspect(store, id, image));
            Assert.Same(run, Run(store, id));
            Assert.Same(damaged, Get<DagRunCheckpointV1>(run, "Checkpoint"));
            Assert.Same(projection, Get<DagRunSnapshotV1>(run, "Snapshot"));
            Assert.Equal(pending, Outbox(store));
            Assert.Equal(tail, Get<List<DagRunRecordV1>>(run, "NewRecords").ToArray());

            Set(run, "Checkpoint", original with { Payload = [1, 2, 3] });
            Assert.NotEqual(dry.Plan, Inspect(store, id, image).Plan);
            Set(run, "Checkpoint", original);
            Set(run, "Snapshot", snapshot with { Nodes = [] });
            Assert.Equal("nodes", Inspect(store, id, image).Reason);
            Set(run, "Snapshot", snapshot);
            Assert.Equal(healthy, Inspect(store, id, image));
        }

        [Fact]
        public async Task HealthyNormalReadDoesNotReplayOrConcealLostHistoryFromVerification()
        {
            var token = TestContext.Current.CancellationToken;
            await using var storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
            var store = storage.GetRequiredService<IWorkflowEventStore>();
            var batches = History("cancellation");
            foreach (var batch in batches) await Commit(store, batch, token);
            var head = batches[^1].DagRun!.Checkpoint;
            var id = head.RunId;
            var image = Capture(store, id);
            var run = Run(store, id);
            var records = Get<List<DagRunRecordV1>>(run, "NewRecords");
            var tail = records[^1];
            records.RemoveAt(records.Count - 1);
            Assert.Equal(head.Payload, (await store.LoadDagRunCheckpointAsync(batches[0].StreamId, token)).Value.Payload);
            var missing = Inspect(store, id, image);
            Assert.Equal(DagVerificationStatus.UnverifiableHistory, missing.Status);
            Assert.Equal(head.StreamVersion.Value, missing.Version);
            Assert.Null(missing.Plan);
            records.Add(tail);
            var intact = Get<DagRunCheckpointV1>(run, "Checkpoint");
            Set(run, "Checkpoint", intact with { Sha256 = "" });
            Assert.Equal(DagVerificationStatus.UnverifiableHistory, Inspect(store, id, image).Status);
            Set(run, "Checkpoint", intact);
            var snapshot = Get<DagRunSnapshotV1>(run, "Snapshot");
            Set(run, "Snapshot", snapshot with { StartKey = new("foreign-binding") });
            Assert.Equal("snapshot-header", Inspect(store, id, image).Reason);
            Set(run, "Snapshot", snapshot);
            Get<IDictionary>(run, "Operations").Remove(tail.OperationId);
            Assert.Equal("missing-receipt", Inspect(store, id, image).Reason);
        }

        [Fact]
        public async Task ContendedGateBoundsCaptureVerificationAndRepairWithoutAPlan()
        {
            var token = TestContext.Current.CancellationToken;
            await using var storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
            var store = storage.GetRequiredService<IWorkflowEventStore>();
            var create = Creation(Initial());
            var id = create.StreamId.DagRunId!.Value;
            await Commit(store, create, token);
            var image = Capture(store, id);
            var gate = (Lock)store.GetType().GetField("gate", Private)!.GetValue(store)!;
            Set(store, "DagVerificationTimeout", TimeSpan.FromMilliseconds(50));
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var release = new ManualResetEventSlim();
            var blocker = Task.Run(() =>
            {
                lock (gate)
                {
                    held.SetResult();
                    release.Wait(TimeSpan.FromSeconds(5), token);
                }
            }, token);
            try
            {
                await held.Task.WaitAsync(token);
                var dry = Inspect(store, id, image);
                Assert.Equal(DagVerificationStatus.UnverifiableHistory, dry.Status);
                Assert.Equal("verification-timeout", dry.Reason);
                Assert.Null(dry.Plan);
                Assert.Equal(dry, Apply(store, id, image, new string('a', 64)));
                var failure = Assert.Throws<TargetInvocationException>(() => Capture(store, id));
                Assert.Contains("verification-timeout", Assert.IsType<InvalidDataException>(failure.InnerException).Message);
            }
            finally
            {
                release.Set();
                await blocker;
            }
            Set(store, "DagVerificationTimeout", TimeSpan.FromSeconds(10));
            Assert.Equal(DagVerificationStatus.Verified, Inspect(store, id, image).Status);
        }

        [Fact]
        public async Task IndependentEvidenceIsStoreBoundAndDoesNotAliasLiveDeliveryBytes()
        {
            var token = TestContext.Current.CancellationToken;
            await using var first = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
            await using var other = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
            var store = first.GetRequiredService<IWorkflowEventStore>();
            var foreign = other.GetRequiredService<IWorkflowEventStore>();
            var create = Creation(Initial());
            var id = create.StreamId.DagRunId!.Value;
            await Commit(store, create, token);
            await Commit(foreign, create, token);
            var image = Capture(store, id);
            var original = Inspect(store, id, image);
            Assert.Equal(DagVerificationStatus.ConflictingEvidence, Inspect(store, id, null).Status);
            Assert.Equal(DagVerificationStatus.ConflictingEvidence, Inspect(foreign, id, image).Status);
            var payload = Assert.Single(Outbox(store)).Payload;
            payload[0] ^= 1;
            var conflict = Inspect(store, id, image);
            Assert.Equal(DagVerificationStatus.ConflictingEvidence, conflict.Status);
            Assert.Null(conflict.Plan);
            payload[0] ^= 1;
            Assert.Equal(original, Inspect(store, id, image));
            await store.AcquireDagRunLeaseAsync(Request(id), token);
            Assert.Equal(DagVerificationStatus.ConflictingEvidence, Inspect(store, id, image).Status);
        }

        // The isolated test owns this idle provider. Reflection keeps fault injection, including
        // arbitrary replacement payloads, out of the provider and its friend list entirely.
        private static object Run(IWorkflowEventStore store, Guid id) =>
            ((IDictionary)store.GetType().GetField("dagRuns", Private)!.GetValue(store)!)[id]!;

        private static IEnumerable<OutboxWrite> Outbox(IWorkflowEventStore store) =>
            ((IDictionary)store.GetType().GetField("outbox", Private)!.GetValue(store)!).Values.Cast<object>()
            .Select(row => Get<OutboxWrite>(row, "Write"));

        private static T Get<T>(object row, string name) =>
            (T)row.GetType().GetProperty(name, Private | BindingFlags.Public)!.GetValue(row)!;

        private static void Set(object row, string name, object value) =>
            row.GetType().GetProperty(name, Private)!.SetValue(row, value);

        private static object Capture(IWorkflowEventStore store, Guid id) =>
            store.GetType().GetMethod("CaptureDagVerificationImage", Private)!.Invoke(store, [id])!;

        private static DagVerificationReport Inspect(IWorkflowEventStore store, Guid id, object? image)
        {
            var report = store.GetType().GetMethod("VerifyDagHistory", Private)!.Invoke(store, [id, image])!;
            return Report(report);
        }

        private static DagVerificationReport Report(object report)
        {
            return new(Get<Guid>(report, "RunId"), Enum.Parse<DagVerificationStatus>(Get<object>(report, "Status").ToString()!),
                Get<string>(report, "Reason"), Get<long?>(report, "Version"), Get<string?>(report, "Plan"));
        }
#endif
    }
}
