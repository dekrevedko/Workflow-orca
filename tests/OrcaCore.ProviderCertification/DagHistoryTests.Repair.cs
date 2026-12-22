#if ORCACORE_DAG_MAINTENANCE
using System.Collections;
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Abstractions.Providers.Dag.Internal;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    public sealed partial class DagHistoryTests
    {
        private static DagVerificationReport Apply(IWorkflowEventStore store, Guid id, object? image, string? plan,
            bool stopped = true, bool confirmed = true) =>
            Report(store.GetType().GetMethod("ApplyDagRepair", Private)!.Invoke(store,
                [id, image, plan, stopped, confirmed])!);

        private static void FailAt(IWorkflowEventStore store, string point)
        {
            var property = store.GetType().GetProperty("DagRepairFailure", Private)!;
            property.SetValue(store, Enum.Parse(property.PropertyType, point));
        }

        private static void Damage(object run, bool checkpoint = true, bool nodes = true)
        {
            if (checkpoint) Set(run, "Checkpoint", Get<DagRunCheckpointV1>(run, "Checkpoint") with { Payload = [] });
            if (nodes) Set(run, "Snapshot", Get<DagRunSnapshotV1>(run, "Snapshot") with { Nodes = [] });
        }

        // Used from the host-level fixtures with real workflow streams. Equality of the
        // pristine and resulting plans includes every captured non-projection field.
        private static void ExerciseRepair(IWorkflowEventStore store, Guid id, bool expectConflict = false)
        {
            var image = Capture(store, id);
            var healthy = Inspect(store, id, image);
            var original = Run(store, id);
            var prior = Get<DagRunSnapshotV1>(original, "Snapshot");
            var checkpoint = Get<DagRunCheckpointV1>(original, "Checkpoint");
            var tail = Get<List<DagRunRecordV1>>(original, "NewRecords").ToArray();
            Damage(original);
            var dry = Inspect(store, id, image);
            Assert.Equal(DagVerificationStatus.ProjectionMismatch, dry.Status);
            var applied = Apply(store, id, image, dry.Plan);
            if (expectConflict)
            {
                Assert.Equal(DagVerificationStatus.ConflictingEvidence, applied.Status);
                Assert.Null(applied.Plan);
                Assert.Same(original, Run(store, id));
                Assert.Empty(Get<DagRunSnapshotV1>(original, "Snapshot").Nodes);
                Assert.Equal(dry, Inspect(store, id, image));
                // Remove the injected projection damage before resuming the original fixture.
                Set(original, "Snapshot", prior);
                Set(original, "Checkpoint", checkpoint);
                Assert.Equal(healthy, Inspect(store, id, image));
                return;
            }
            Assert.Equal("repaired", applied.Reason);
            var restored = Run(store, id);
            Assert.NotSame(original, restored);
            Assert.Equal(healthy, Inspect(store, id, image));
            Assert.Equal(checkpoint.Payload, Get<DagRunCheckpointV1>(restored, "Checkpoint").Payload);
            Assert.Same(prior.Graph, Get<DagRunSnapshotV1>(restored, "Snapshot").Graph);
            Assert.Equal(tail, Get<List<DagRunRecordV1>>(restored, "NewRecords").ToArray());
            Assert.Equal("unchanged", Apply(store, id, image, dry.Plan).Reason);
            Assert.Same(restored, Run(store, id));
        }

        [Fact]
        [Trait("AC", "AC-681")]
        public async Task ColdReplacementResumesTheOriginalTypedWaitAndCompletesExactlyOnce()
        {
            await using var storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
            var store = storage.GetRequiredService<IWorkflowEventStore>();
            await ExerciseTypedSubscriptionChildAsync(
                () => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().AddSingleton(store.GetType(), store),
                TestContext.Current.CancellationToken, id => ExerciseRepair(store, id));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        [Trait("AC", "AC-681")]
        public async Task HostReplacementDeliversOnlyTheSurvivingChildDuties(bool cancel)
        {
            await using var storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
            var store = storage.GetRequiredService<IWorkflowEventStore>();
            var cuts = new List<string>();
            await RepairAndResumeAsync(
                () => new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().AddSingleton(store.GetType(), store),
                cancel, cut =>
                {
                    cuts.Add(cut);
                    var id = OnlyRunId(store);
                    CheckIndependentDuties(store, id, cut);
                    ExerciseRepair(store, id);
                    return Task.CompletedTask;
                }, TestContext.Current.CancellationToken);
            string[] expected = cancel ? ["cancelling", "terminal"] : ["pending-start", "waiting", "pending-join", "terminal"];
            Assert.Equal(expected, cuts);
        }

        private static Guid OnlyRunId(IWorkflowEventStore store) =>
            Assert.Single(((IDictionary)store.GetType().GetField("dagRuns", Private)!.GetValue(store)!).Keys.Cast<Guid>());

        // Simulate a falsely trusted backup already missing a required duty or containing a
        // conflicting child. Matching the backup cannot override the independent checks.
        private static void CheckIndependentDuties(IWorkflowEventStore store, Guid id, string cut)
        {
            var snapshot = Get<DagRunSnapshotV1>(Run(store, id), "Snapshot");
            var child = Assert.Single(snapshot.Nodes).ChildInstanceId!;
            IDictionary Table(string name) => (IDictionary)store.GetType().GetField(name, Private)!.GetValue(store)!;
            var kind = cut switch
            {
                "pending-start" => "dag-child-start-v1",
                "cancelling" => "dag-child-cancel-v1",
                "pending-join" => "dag-child-join-v1",
                _ => null
            };
            if (kind is not null)
            {
                var outbox = Table("outbox");
                var key = Assert.Single(Outbox(store), w => w.Kind == kind).OutboxRecordId;
                var duty = outbox[key];
                outbox.Remove(key);
                try { ExerciseRepair(store, id, expectConflict: true); }
                finally { outbox.Add(key, duty); }
            }
            if (cut != "waiting") return;
            var stream = (IList)Table("streams")[new WorkflowStreamId(child)]!;
            var start = Assert.IsType<WorkflowStartedEvent>(stream[0]);
            stream[0] = start with { ParentInstanceId = InstanceId.Parse(Guid.NewGuid().ToString("D")) };
            try { ExerciseRepair(store, id, expectConflict: true); }
            finally { stream[0] = start; }

            var authority = Assert.IsType<InstanceAuthority>(Table("authorities")[child.Value]);
            var pending = Guid.NewGuid();
            var check = new SettlementCheck(DateTimeOffset.UnixEpoch, 2, "pending", authority.Store);
            authority.Settlements.Add(pending, check);
            try
            {
                ExerciseRepair(store, id, expectConflict: true);
                Assert.Same(check, authority.Settlements[pending]);
            }
            finally { authority.Settlements.Remove(pending); }
        }

        [Fact]
        [Trait("AC", "AC-681")]
        public async Task RepairDoesNotAcknowledgeIndependentProtectedSettlement()
        {
            var token = TestContext.Current.CancellationToken;
            await using var storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
            var store = storage.GetRequiredService<IWorkflowEventStore>();
            var owner = Assert.IsAssignableFrom<IInstanceAuthorityStore>(store);
            var instance = Guid.NewGuid();
            var pending = Guid.NewGuid();
            var check = await owner.UpdateAuthorityAsync(instance, (row, now) =>
            {
                row.DispositionReceipts.Add("dispatch", "confirmed");
                return row.Settlements[pending] = new(now, 4, "pending", row.Store);
            }, token);
            var initial = Initial();
            await Commit(store, Creation(initial), token);
            ExerciseRepair(store, initial.RunId);
            Assert.True(await owner.UpdateAuthorityAsync(instance, (row, _) =>
            {
                Assert.Equal("confirmed", row.DispositionReceipts["dispatch"]);
                Assert.Same(check, row.Settlements[pending]);
                Assert.Empty(row.SettlementHistory);
                return true;
            }, token));
        }

        [Theory]
        [InlineData("None", false, true)]
        [InlineData("BeforeSwap", true, false)]
        [InlineData("AfterSwap", true, true)]
        [InlineData("AfterCommit", true, true)]
        [Trait("AC", "AC-680")]
        public async Task AtomicRepairLeavesOldOrCompleteNewProjectionAndSupportsExactRetry(
            string fault, bool checkpoint, bool nodes)
        {
            var token = TestContext.Current.CancellationToken;
            await using var storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
            var store = storage.GetRequiredService<IWorkflowEventStore>();
            var create = Creation(Initial());
            await Commit(store, create, token);
            var id = create.StreamId.DagRunId!.Value;
            var image = Capture(store, id);
            var good = Inspect(store, id, image);
            var old = Run(store, id);
            Assert.Equal("unchanged", Apply(store, id, image, good.Plan).Reason);
            Assert.Same(old, Run(store, id));
            Damage(old, checkpoint, nodes);
            var broken = Inspect(store, id, image);
            Assert.Equal(DagVerificationStatus.ProjectionMismatch, broken.Status);
            Assert.Equal("stale-plan", Apply(store, id, image, good.Plan).Reason);
            Assert.Equal("isolation-required", Apply(store, id, image, broken.Plan, stopped: false).Reason);
            Assert.Equal("isolation-required", Apply(store, id, image, broken.Plan, confirmed: false).Reason);
            Assert.Equal("missing-image-or-plan", Apply(store, id, null, broken.Plan).Reason);
            Assert.Equal(broken, Inspect(store, id, image));

            if (fault != "None")
            {
                FailAt(store, fault);
                var failure = Assert.Throws<TargetInvocationException>(() => Apply(store, id, image, broken.Plan));
                Assert.IsType<IOException>(failure.InnerException);
                Assert.Equal(fault == "AfterCommit" ? good : broken, Inspect(store, id, image));
                Assert.Equal(fault != "AfterCommit", ReferenceEquals(old, Run(store, id)));
                FailAt(store, "None");
            }

            var result = Apply(store, id, image, broken.Plan);
            Assert.Equal(fault == "AfterCommit" ? "unchanged" : "repaired", result.Reason);
            Assert.Equal(good, Inspect(store, id, image));
            var restored = Run(store, id);
            Assert.NotSame(old, restored);
            Assert.Equal("unchanged", Apply(store, id, image, broken.Plan).Reason);
            Assert.Equal("stale-plan", Apply(store, id, image, new string('a', 64)).Reason);
            Assert.Same(restored, Run(store, id));
            Assert.Equal(create.DagRun!.Checkpoint.Payload,
                (await store.LoadDagRunCheckpointAsync(create.StreamId, token)).Value.Payload);
            Assert.Equal(new StreamVersion(1), (await store.AppendAsync(create, token)).Value.NewVersion);
            Assert.Equal(good, Inspect(store, id, image));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        [Trait("AC", "AC-680")]
        public async Task ConcurrentObserverCanOnlyReadTheCommittedProjection(bool fail)
        {
            using var watchdog = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            watchdog.CancelAfter(TimeSpan.FromSeconds(30));
            var token = watchdog.Token;
            await using var storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
            var store = storage.GetRequiredService<IWorkflowEventStore>();
            var create = Creation(Initial());
            await Commit(store, create, token);
            var id = create.StreamId.DagRunId!.Value;
            var image = Capture(store, id);
            var good = Inspect(store, id, image);
            Damage(Run(store, id));
            var broken = Inspect(store, id, image);
            using var arrived = new ManualResetEventSlim();
            using var resume = new ManualResetEventSlim();
            Set(store, "DagRepairPause", (arrived, resume));
            if (fail) FailAt(store, "AfterSwap");
            var repair = Task.Run(() => Apply(store, id, image, broken.Plan), token);
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<DagVerificationReport> observer;
            try
            {
                Assert.True(arrived.Wait(TimeSpan.FromSeconds(4), token));
                observer = Task.Run(() =>
                {
                    started.SetResult();
                    return Inspect(store, id, image);
                }, token);
                await started.Task.WaitAsync(token);
                Assert.False(observer.IsCompleted);
            }
            finally { resume.Set(); }
            if (fail)
                Assert.IsType<IOException>((await Assert.ThrowsAsync<TargetInvocationException>(() => repair)).InnerException);
            else
                Assert.Equal("repaired", (await repair).Reason);
            Assert.Equal(fail ? broken : good, await observer);
        }

        [Theory]
        [InlineData("lease")]
        [InlineData("live-at-capture")]
        [InlineData("other-owner-at-capture")]
        [InlineData("missing-turn-at-capture")]
        [InlineData("invalid-notice-at-capture")]
        [InlineData("observe")]
        [InlineData("outbox")]
        [InlineData("retention")]
        [InlineData("operation")]
        [InlineData("append")]
        [InlineData("child-collision")]
        [Trait("AC", "AC-680")]
        public async Task StaleOrAmbiguousEvidenceCannotAuthorizeAnApply(string conflict)
        {
            var token = TestContext.Current.CancellationToken;
            await using var storage = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
            var store = storage.GetRequiredService<IWorkflowEventStore>();
            var initial = Initial();
            var create = Creation(initial);
            var id = initial.RunId;
            await Commit(store, create, token);
            switch (conflict)
            {
                case "live-at-capture":
                    await store.AcquireDagRunLeaseAsync(Request(id), token);
                    break;
                case "other-owner-at-capture":
                    var other = Initial();
                    await Commit(store, Creation(other), token);
                    await store.AcquireDagRunLeaseAsync(Request(other.RunId), token);
                    break;
                case "missing-turn-at-capture":
                    var held = await store.AcquireDagRunLeaseAsync(Request(id), token);
                    await store.ReleaseDagRunLeaseAsync(held.Fence!, token);
                    Get<IDictionary>(Run(store, id), "Requests").Clear();
                    break;
                case "invalid-notice-at-capture":
                    Assert.Single(Outbox(store)).Payload[0] ^= 1;
                    break;
            }
            var image = Capture(store, id);
            var old = Run(store, id);
            Damage(old, nodes: false);
            var broken = Inspect(store, id, image);
            switch (conflict)
            {
                case "lease":
                    var request = Request(id);
                    var grant = await store.AcquireDagRunLeaseAsync(request, token);
                    await store.RenewDagRunLeaseAsync(request with { ExpectedFence = grant.Fence!.Token }, token);
                    break;
                case "observe":
                    await store.SubscribeDagRunAsync(new(Guid.NewGuid(), Guid.NewGuid(), id,
                        new(1), TimeSpan.FromSeconds(20)), token);
                    break;
                case "outbox":
                    Assert.Single(Outbox(store)).Payload[0] ^= 1;
                    break;
                case "retention":
                    Get<List<DagRunRecordV1>>(old, "NewRecords").Clear();
                    break;
                case "operation":
                    Get<IDictionary>(old, "Operations").Clear();
                    break;
                case "append":
                    var owner = await store.AcquireDagRunLeaseAsync(Request(id), token);
                    Assert.True((await store.AppendAsync(Admit(initial, owner.Fence!), token)).IsSuccess);
                    await store.ReleaseDagRunLeaseAsync(owner.Fence!, token);
                    break;
                case "child-collision":
                    var collision = Initial() with { RunId = DagRunStateReducer.ChildId(id, 0) };
                    await Commit(store, Creation(collision), token);
                    break;
            }
            var before = Run(store, id);
            var checkpoint = Get<DagRunCheckpointV1>(before, "Checkpoint");
            var report = Apply(store, id, image, broken.Plan);
            Assert.True(report.Status is DagVerificationStatus.UnverifiableHistory or DagVerificationStatus.ConflictingEvidence);
            Assert.Null(report.Plan);
            Assert.Same(before, Run(store, id));
            Assert.Same(checkpoint, Get<DagRunCheckpointV1>(before, "Checkpoint"));
        }

        [Fact]
        [Trait("AC", "AC-681")]
        public async Task RepairPreservesExpiredObserversQueueFencesAndOriginalReceipts()
        {
            var token = TestContext.Current.CancellationToken;
            var time = new RepairClock();
            await using var storage = new ServiceCollection().AddSingleton<TimeProvider>(time)
                .AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
            var store = storage.GetRequiredService<IWorkflowEventStore>();
            var initial = Initial();
            var create = Creation(initial);
            var id = initial.RunId;
            await Commit(store, create, token);
            var lease = (await store.AcquireDagRunLeaseAsync(Request(id), token)).Fence!;
            var waiting = Request(id);
            Assert.Equal(DagRunLeaseOutcomeV1.Queued, (await store.AcquireDagRunLeaseAsync(waiting, token)).Outcome);
            await store.ReleaseDagRunLeaseAsync(lease, token);
            await store.SubscribeDagRunAsync(new(Guid.NewGuid(), Guid.NewGuid(), id, new(1), TimeSpan.FromSeconds(1)), token);
            time.Now += TimeSpan.FromSeconds(2);
            ExerciseRepair(store, id);
            Assert.Equal(1, await store.PruneExpiredDagRunObserversAsync(10, token));
            Assert.Equal(new StreamVersion(1), (await store.AppendAsync(create, token)).Value.NewVersion);
            var stale = await store.AppendAsync(Admit(initial, lease), token);
            Assert.True(stale.IsFailure);
            Assert.StartsWith("DAG_STALE_FENCE", stale.Error.Message);
            var granted = (await store.AcquireDagRunLeaseAsync(waiting, token)).Fence!;
            Assert.True(granted.Token > lease.Token);
            var next = Admit(initial, granted);
            Assert.True((await store.AppendAsync(next, token)).IsSuccess);
            Assert.Equal(new StreamVersion(2), (await store.AppendAsync(next, token)).Value.NewVersion);
        }

        private sealed class RepairClock : TimeProvider
        {
            internal DateTimeOffset Now = DateTimeOffset.UtcNow;
            public override DateTimeOffset GetUtcNow() => Now;
        }
    }
}
#endif
