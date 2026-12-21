using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

// AC-684. Use independent roots into one fresh database, or the same root for InMemory.
public static class GroupedContinuationCertification
{
    public static async Task VerifyAsync(IServiceProvider first, IServiceProvider second, CancellationToken token)
    {
        var events = first.GetRequiredService<IWorkflowEventStore>();
        var store = first.GetRequiredService<IWorkflowOutboxStore>();
        var peer = second.GetRequiredService<IWorkflowOutboxStore>();
        Assert.IsAssignableFrom<IGroupedContinuationClaims>(store);
        Assert.IsAssignableFrom<IGroupedContinuationClaims>(peer);
        var incarnation = first.GetRequiredService<IWorkflowContractCatalog>().Incarnation;
        Assert.Equal(incarnation, second.GetRequiredService<IWorkflowContractCatalog>().Incarnation);
        var clock = Assert.IsAssignableFrom<IFencedTimerScheduler>(store).InstanceAuthorityClock;
        var other = Assert.IsAssignableFrom<IFencedTimerScheduler>(peer).InstanceAuthorityClock;
        var saved = (clock.TestUtcNow, other.TestUtcNow);
        var now = ProviderNativeFaultCertification.Now;
        clock.TestUtcNow = other.TestUtcNow = () => now;
        try
        {
            // A distinct binding per case prevents work left for another worker from
            // participating in a later selection without suppressing its durable wake.
            Case NewCase() => new(events, store, peer, incarnation, token);
            await NewCase().HeadsBeforeExtrasAsync();
            await NewCase().RoundAndRowBoundsAsync();
            await NewCase().CompetingClaimsAsync();
            await NewCase().PartialDispositionAsync(delta => now += delta);
            foreach (var legacyFirst in new[] { true, false })
            {
                await NewCase().LegacySingletonAsync(legacyFirst, ordinaryFirst: false);
                await NewCase().LegacySingletonAsync(legacyFirst, ordinaryFirst: true);
            }
            await NewCase().FiltersBeforeRankingAsync();
            await NewCase().AppendedConstraintsAsync(now, delta => now += delta);
        }
        finally
        {
            (clock.TestUtcNow, other.TestUtcNow) = saved;
        }
    }

    private sealed class Case(IWorkflowEventStore events, IWorkflowOutboxStore store,
        IWorkflowOutboxStore peer, Guid incarnation, CancellationToken token)
    {
        private static readonly TimeSpan Lease = TimeSpan.FromSeconds(5);
        private readonly DefinitionId definition = DefinitionId.New();

        private WorkerActivation Binding => new(WorkerCapabilities.DefinitionKey(definition.Value, 1),
            WorkerCapabilities.ExecutionKey(definition.Value, 1, "plan", "digest"), ["reader/v1"]);

        private WorkerCapabilities Worker => new(incarnation, new HashSet<string> { Binding.Definition },
            new HashSet<string> { Binding.Execution }, new HashSet<string>(Binding.Readers), new HashSet<string>())
            { Partition = "billing" };

        // Deliberately disagree with the provider's clock.
        private OutboxClaimRequest Request(int workers, int extras, int perInstance, int maxCount) =>
            new(maxCount, ProviderNativeFaultCertification.Now.AddDays(-1), Lease)
            {
                Capabilities = Worker,
                KindSelector = OutboxKindSelector.Including(OutboxKinds.Continue),
                Grouping = new ContinuationClaimBudget(workers, extras, perInstance)
            };

        private static OutboxWrite Wake(Guid? target) =>
            new(OutboxRecordId.New(), OutboxKinds.Continue, [1]) { WorkerInstanceId = target };

        private async Task<OutboxWrite[]> SeedAsync(int count, WorkerActivation? activation = null)
        {
            var id = InstanceId.Parse(Guid.CreateVersion7().ToString());
            var rows = Enumerable.Range(0, count).Select(_ => Wake(id.Value)).ToArray();
            Assert.True((await events.AppendAsync(new ProviderCommitBatch
            {
                StreamId = new(id), ExpectedVersion = StreamVersion.Empty,
                Activation = activation ?? Binding, OutboxRecords = rows
            }, token)).IsSuccess);
            return rows;
        }

        private static void AssertMembers(IReadOnlyList<OutboxWrite> actual, params OutboxWrite[] expected)
        {
            Assert.Equal(expected.Length, actual.Count);
            var byId = expected.ToDictionary(row => row.OutboxRecordId);
            foreach (var row in actual)
            {
                Assert.True(byId.Remove(row.OutboxRecordId, out var original));
                Assert.Equal(OutboxKinds.Continue, row.Kind);
                Assert.Equal(original.WorkerInstanceId, row.WorkerInstanceId);
                Assert.Equal(original.WorkerInstanceId, row.ClaimedStreamId);
                Assert.Equal(original.DispatchAttempt + 1, row.DispatchAttempt);
            }
        }

        internal async Task HeadsBeforeExtrasAsync()
        {
            var a = await SeedAsync(5);
            var b = await SeedAsync(1);
            var c = await SeedAsync(1);
            var claimed = await store.ClaimAsync(Request(2, 2, 3, 4), token);
            AssertMembers(claimed, a[0], b[0], a[1], a[2]);
            foreach (var row in claimed)
                Assert.True(await store.ReleaseAsync(row.OutboxRecordId, row.DispatchAttempt, token));

            // Two remaining A rows and C precede both the released B and a new D.
            await SeedAsync(1);
            AssertMembers(await peer.ClaimAsync(Request(2, 0, 1, 2), token), a[3], c[0]);
        }

        internal async Task RoundAndRowBoundsAsync()
        {
            var a = await SeedAsync(4);
            var b = await SeedAsync(4);
            // Two extras buy one more row for each key. An unused third worker
            // cannot be exchanged for another extra, even with space in the read.
            AssertMembers(await store.ClaimAsync(Request(3, 2, 4, 5), token), a[0], b[0], a[1], b[1]);
            var c = await SeedAsync(4);
            var d = await SeedAsync(1);
            AssertMembers(await store.ClaimAsync(Request(2, 2, 2, 4), token), c[0], d[0], c[1]);
            var e = await SeedAsync(4);
            var f = await SeedAsync(4);
            AssertMembers(await store.ClaimAsync(Request(2, 2, 3, 3), token), e[0], f[0], e[1]);
        }

        internal async Task AppendedConstraintsAsync(DateTimeOffset now, Action<TimeSpan> advance)
        {
            var id = InstanceId.Parse(Guid.CreateVersion7().ToString());
            var future = Wake(id.Value) with { RetryNotBefore = now.AddMinutes(1) };
            var foreign = Wake(id.Value) with { Destination = "foreign" };
            Assert.True((await events.AppendAsync(new ProviderCommitBatch
            {
                StreamId = new(id), ExpectedVersion = StreamVersion.Empty, Activation = Binding,
                OutboxRecords = [future, foreign]
            }, token)).IsSuccess);
            var ready = await SeedAsync(1);
            var request = Request(1, 1, 2, 2);
            AssertMembers(await peer.ClaimAsync(request, token), ready);
            Assert.Empty(await store.ClaimAsync(request with { Grouping = null }, token));
            var routed = await peer.ClaimAsync(request with { Capabilities = Worker with { Destination = "foreign" } }, token);
            AssertMembers(routed, foreign);
            Assert.True(await peer.MarkAsync(foreign.OutboxRecordId, routed[0].DispatchAttempt,
                OutboxRecordState.Dispatched, token));
            advance(TimeSpan.FromMinutes(1));
            AssertMembers(await store.ClaimAsync(request, token), future);
        }

        internal async Task FiltersBeforeRankingAsync()
        {
            var unsupported = await SeedAsync(2, Binding with { Execution = "unavailable/v2" });
            var unreadable = await SeedAsync(2, Binding with { Readers = ["reader/missing"] });
            var foreign = await SeedAsync(2);
            var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(events);
            await authority.UpdateAuthorityAsync(foreign[0].WorkerInstanceId!.Value, (row, _) =>
            {
                row.Partition = "foreign";
                return true;
            }, token);

            var id = InstanceId.Parse(Guid.CreateVersion7().ToString());
            var wrongTarget = Wake(Guid.NewGuid());
            var missingProof = Wake(id.Value);
            var batch = new ProviderCommitBatch
            {
                StreamId = new(id), ExpectedVersion = StreamVersion.Empty, OutboxRecords = [wrongTarget]
            };
            Assert.True((await events.AppendAsync(batch, token)).IsFailure);
            Assert.False((await store.GetStateAsync(wrongTarget.OutboxRecordId, token)).HasValue);
            var status = new OutboxWrite(OutboxRecordId.New(), "status", [2]);
            Assert.True((await events.AppendAsync(batch with { OutboxRecords = [missingProof, status] }, token)).IsSuccess);
            var ready = await SeedAsync(3);
            var request = Request(1, 2, 3, 3);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.ClaimAsync(
                request with { Capabilities = Worker with { Incarnation = Guid.NewGuid() } }, token));
            AssertMembers(await store.ClaimAsync(request, token), ready);
            foreach (var row in unsupported.Concat(unreadable).Concat(foreign).Append(missingProof).Append(status))
                Assert.Equal(OutboxRecordState.Pending, (await peer.GetStateAsync(row.OutboxRecordId, token)).Value);
            var external = new OutboxClaimRequest(1, default, Lease) { KindSelector = OutboxKindSelector.Including("status") };
            Assert.Equal(status.OutboxRecordId, Assert.Single(await peer.ClaimAsync(external, token)).OutboxRecordId);
        }

        internal async Task CompetingClaimsAsync()
        {
            var a = await SeedAsync(3);
            var grouped = Request(1, 1, 2, 2);
            var ordinary = grouped with { Grouping = null, MaxCount = 1 };
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<IReadOnlyList<OutboxWrite>> RaceAsync(IWorkflowOutboxStore claimant, OutboxClaimRequest request)
            {
                await start.Task.WaitAsync(token);
                return await claimant.ClaimAsync(request, token);
            }

            var one = RaceAsync(store, grouped);
            var two = RaceAsync(peer, ordinary);
            start.SetResult();
            var winners = await Task.WhenAll(one, two);
            if (winners[0].Count == 0)
                Assert.Equal(a[0].OutboxRecordId, Assert.Single(winners[1]).OutboxRecordId);
            else
            {
                AssertMembers(winners[0], a[0], a[1]);
                Assert.Empty(winners[1]);
            }
            Assert.Empty(await peer.ClaimAsync(grouped, token));
            Assert.Empty(await store.ClaimAsync(ordinary, token));
        }

        internal async Task PartialDispositionAsync(Action<TimeSpan> advance)
        {
            var a = await SeedAsync(3);
            var grouped = Request(1, 2, 3, 3);
            var prior = await store.ClaimAsync(grouped, token);
            AssertMembers(prior, a);
            var finished = prior[0];
            Assert.True(await store.MarkAsync(finished.OutboxRecordId, finished.DispatchAttempt,
                OutboxRecordState.Dispatched, token));
            Assert.True(await store.ReleaseAsync(prior[1].OutboxRecordId, prior[1].DispatchAttempt, token));

            // The live third member excludes a released sibling even on a fast client.
            advance(Lease - TimeSpan.FromMilliseconds(1));
            var fast = grouped with { ClaimedAt = ProviderNativeFaultCertification.Now.AddDays(1) };
            Assert.Empty(await peer.ClaimAsync(fast, token));
            Assert.Empty(await peer.ClaimAsync(fast with { Grouping = null }, token));
            advance(TimeSpan.FromMilliseconds(1));
            var replacements = await peer.ClaimAsync(grouped, token);
            AssertMembers(replacements, prior[1], prior[2]);
            foreach (var old in prior.Skip(1))
            {
                Assert.False(await store.ReleaseAsync(old.OutboxRecordId, old.DispatchAttempt, token));
                Assert.False(await store.MarkPoisonedAsync(old.OutboxRecordId, old.DispatchAttempt, "stale", null, token));
                Assert.False(await store.MarkAsync(old.OutboxRecordId, old.DispatchAttempt, OutboxRecordState.Dispatched, token));
            }
            foreach (var current in replacements)
                Assert.True(await peer.MarkAsync(current.OutboxRecordId, current.DispatchAttempt,
                    OutboxRecordState.Dispatched, token));
            Assert.Empty(await store.ClaimAsync(grouped, token));
        }

        internal async Task LegacySingletonAsync(bool legacyFirst, bool ordinaryFirst)
        {
            var id = InstanceId.Parse(Guid.CreateVersion7().ToString());
            var start = new WorkflowStartedEvent
            {
                InstanceId = id, DefinitionId = definition, DefinitionVersion = DefinitionVersion.Initial,
                EventId = EventId.Create(Guid.CreateVersion7().ToString()), CommandId = CommandId.New(),
                CausationId = CausationId.New(), OccurredAt = ProviderNativeFaultCertification.Now,
                DefinitionFingerprint = "plan", ContractDigest = "digest"
            };
            var legacy = Wake(null);
            var tagged = Wake(id.Value);
            // The committed start supplies the binding for repair. Neither payload
            // is trusted as an instance coordinate.
            Assert.True((await events.AppendAsync(new ProviderCommitBatch
            {
                StreamId = new(id), ExpectedVersion = StreamVersion.Empty, Events = [start],
                OutboxRecords = legacyFirst ? [legacy, tagged] : [tagged, legacy]
            }, token)).IsSuccess);
            var request = Request(1, 1, 2, 2);
            Assert.Empty(await store.ClaimAsync(request with
                { Capabilities = Worker with { Executions = new HashSet<string>() } }, token));
            var ordinary = request with { Grouping = null, MaxCount = 1 };
            var read = ordinaryFirst ? ordinary : request;
            foreach (var expected in legacyFirst ? new[] { legacy, tagged } : [tagged, legacy])
            {
                var returned = Assert.Single(await store.ClaimAsync(read, token));
                Assert.Equal(expected.OutboxRecordId, returned.OutboxRecordId);
                if (read.Grouping is not null || expected.WorkerInstanceId is null)
                    Assert.Equal(id.Value, returned.ClaimedStreamId);
                read = request;
                Assert.Equal(1, returned.DispatchAttempt);
                Assert.Empty(await peer.ClaimAsync(request, token));
                Assert.Empty(await peer.ClaimAsync(request with { Grouping = null }, token));
                Assert.True(await store.MarkAsync(returned.OutboxRecordId, returned.DispatchAttempt,
                    OutboxRecordState.Dispatched, token));
            }
        }
    }
}
