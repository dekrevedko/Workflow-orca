using System.Diagnostics.Metrics;
using OrcaCore.Abstractions.Diagnostics;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;
using OrcaCore.Engine.Durable.Diagnostics;
using Xunit;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    public static async Task ExactDagPressureAsync(IWorkflowEventStore store, IWorkflowOutboxStore outbox, CancellationToken token)
    {
        const string ready = "dag-run-ready-v1";
        const string start = "dag-child-start-v1";
        const string external = "pressure-application";
        var observerHost = Guid.NewGuid();
        var subscriptionIds = new HashSet<Guid>();
        var runIds = new HashSet<Guid>();
        async Task<OutboxRecordId> SeedDagAsync(int observers)
        {
            var run = Initial();
            Assert.True(runIds.Add(run.RunId));
            Assert.True((await store.AppendAsync(Creation(run), token)).IsSuccess);
            for (var i = 0; i < observers; i++)
            {
                var subscription = new DagRunSubscriptionV1(Guid.NewGuid(), observerHost, run.RunId,
                    new StreamVersion(1), TimeSpan.FromSeconds(30));
                Assert.True(subscriptionIds.Add(subscription.SubscriptionId));
                Assert.Equal(DagRunSubscribeOutcomeV1.Subscribed, (await store.SubscribeDagRunAsync(subscription, token)).Outcome);
            }
            var grant = await store.AcquireDagRunLeaseAsync(Request(run.RunId), token);
            Assert.Equal(DagRunLeaseOutcomeV1.Granted, grant.Outcome);
            var admission = Admit(run, grant.Fence!);
            Assert.True((await store.AppendAsync(admission, token)).IsSuccess);
            Assert.Equal(DagRunLeaseOutcomeV1.Released, (await store.ReleaseDagRunLeaseAsync(grant.Fence!, token)).Outcome);
            return Assert.Single(admission.OutboxRecords).OutboxRecordId;
        }
        async Task<OutboxRecordId[]> SeedExternalAsync(int count)
        {
            var instance = InstanceId.Parse(Guid.NewGuid().ToString("D"));
            var rows = Enumerable.Range(0, count).Select(_ => new OutboxWrite(OutboxRecordId.New(), external, [7])).ToArray();
            var batch = new ProviderCommitBatch
            {
                StreamId = new(instance), ExpectedVersion = StreamVersion.Empty,
                Events = [new WorkflowStartedEvent
                {
                    EventId = EventId.Create(Guid.NewGuid().ToString("N")), InstanceId = instance,
                    CommandId = CommandId.New(), CausationId = CausationId.New(), OccurredAt = DateTimeOffset.UtcNow,
                    DefinitionId = DefinitionId.New(), DefinitionVersion = DefinitionVersion.Initial
                }],
                OutboxRecords = rows
            };
            Assert.True((await store.AppendAsync(batch, token)).IsSuccess);
            return rows.Select(row => row.OutboxRecordId).ToArray();
        }
        for (var i = 0; i < 3; i++) await SeedDagAsync(2);
        var externalIds = await SeedExternalAsync(6);
        var claim = new OutboxClaimRequest(100, DateTimeOffset.UtcNow, TimeSpan.FromMinutes(10));
        var internalRows = await outbox.ClaimAsync(claim with { KindSelector = OutboxKindSelector.Including(ready, start) }, token);
        Assert.Equal(9, internalRows.Count);
        Assert.All(internalRows, row => { Assert.Null(row.RecipientHostId); Assert.Null(row.DagRunSubscriptionId); Assert.Contains(row.DagRunOwner!.Value, runIds); });
        Assert.Equal(6, internalRows.Count(row => row.Kind == ready));
        Assert.Equal(3, internalRows.Count(row => row.Kind == start));
        var observerRows = await outbox.ClaimAsync(claim with { RecipientHostId = observerHost, KindSelector = OutboxKindSelector.Including(ready) }, token);
        Assert.Equal(6, observerRows.Count);
        Assert.All(observerRows, row => { Assert.Equal(observerHost, row.RecipientHostId); Assert.Contains(row.DagRunSubscriptionId!.Value, subscriptionIds); });
        var applicationRows = await outbox.ClaimAsync(claim with { KindSelector = OutboxKindSelector.Including(external) }, token);
        Assert.Equal(6, applicationRows.Count);
        Assert.True(externalIds.ToHashSet().SetEquals(applicationRows.Select(row => row.OutboxRecordId)));

        async Task MarkAsync(IReadOnlyList<OutboxWrite> rows, int retry, int poison)
        {
            for (var i = 0; i < rows.Count; i++)
            {
                if (i < retry) Assert.True(await outbox.MarkAsync(rows[i].OutboxRecordId, rows[i].DispatchAttempt, OutboxRecordState.Retryable, token));
                else if (i < retry + poison) Assert.True(await outbox.MarkPoisonedAsync(rows[i].OutboxRecordId, rows[i].DispatchAttempt, "PRESSURE-TEST", null, token));
                var expected = i < retry ? OutboxRecordState.Retryable : i < retry + poison ? OutboxRecordState.Poisoned : OutboxRecordState.Claimed;
                var state = await outbox.GetStateAsync(rows[i].OutboxRecordId, token);
                Assert.True(state.HasValue);
                Assert.Equal(expected, state.Value);
            }
        }
        await MarkAsync(internalRows, 2, 3);
        await MarkAsync(observerRows, 1, 2);
        await MarkAsync(applicationRows, 3, 1);
        // The fourth graph creates one pending observer notice, two progression
        // notices and one child-start notice; no hosted sweeps or pumps run.
        var pendingChild = await SeedDagAsync(1);
        Assert.Equal(OutboxRecordState.Pending, (await outbox.GetStateAsync(pendingChild, token)).Value);
        var pendingExternal = await SeedExternalAsync(2);
        foreach (var id in pendingExternal) Assert.Equal(OutboxRecordState.Pending, (await outbox.GetStateAsync(id, token)).Value);
        var operational = (IWorkflowOperationalStore)store;
        var statistics = await operational.GetOperatorStatisticsAsync(token);
        var p = statistics.Pressure;
        Assert.Equal((3L, 2L, 4L, 3L), (p.InternalDagPendingCount, p.InternalDagRetryableCount, p.InternalDagClaimedCount, p.InternalDagPoisonedCount));
        Assert.Equal((1L, 1L, 3L, 2L), (p.DagObserverPendingCount, p.DagObserverRetryableCount, p.DagObserverClaimedCount, p.DagObserverPoisonedCount));
        Assert.Equal((2L, 3L, 2L, 1L), (p.ExternalOutboxPendingCount, p.ExternalOutboxRetryableCount, p.ExternalOutboxClaimedCount, p.ExternalOutboxPoisonedCount));
        Assert.Equal(7, p.ActiveDagObserverCount);
        Assert.Equal(0, p.ExpiredDagObserverCount);
        Assert.Equal(4, p.ActiveDagRunCount);
        Assert.Equal(8, p.DagRunStreamEventCount);
        Assert.Equal(4, p.DagRunCheckpointCount);
        Assert.Equal(0, p.DagRunCheckpointLag);
        Assert.Equal(10, p.StreamEventCount);
        Assert.Equal(4, p.CheckpointCount);
        AssertGauges(statistics);

        var values = new List<(string Name, long Value, KeyValuePair<string, object?>[] Tags)>();
        using var listener = new MeterListener
        {
            InstrumentPublished = (instrument, current) =>
            {
                if (instrument.Meter.Name == OrcaCoreDiagnostics.DurableSourceName &&
                    instrument.Name is OrcaCoreMetrics.ExternalOutboxPendingCount or OrcaCoreMetrics.OutboxPending or
                        OrcaCoreMetrics.StreamEvents or OrcaCoreMetrics.CheckpointsCount or OrcaCoreMetrics.CheckpointsLag)
                    current.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => values.Add((instrument.Name, value, tags.ToArray())));
        listener.Start();
        OrcaCoreDurableDiagnostics.RefreshOperatorStatistics(statistics, []);
        listener.RecordObservableInstruments();
        var states = new[] { OrcaCoreDiagnostics.PendingOutboxState, OrcaCoreDiagnostics.RetryableOutboxState,
            OrcaCoreDiagnostics.ClaimedOutboxState, OrcaCoreDiagnostics.PoisonedOutboxState };
        var externalCounts = new long[] { 2, 3, 2, 1 };
        var aggregateCounts = new long[] { 5, 5, 6, 4 };
        Assert.Equal(4, values.Count(value => value.Name == OrcaCoreMetrics.ExternalOutboxPendingCount));
        Assert.Equal(4, values.Count(value => value.Name == OrcaCoreMetrics.OutboxPending));
        for (var i = 0; i < states.Length; i++)
        {
            var state = states[i];
            Assert.Single(values, v => v.Name == OrcaCoreMetrics.ExternalOutboxPendingCount && v.Value == externalCounts[i] &&
                v.Tags.Length == 3 &&
                v.Tags.Any(t => t.Key == OrcaCoreDiagnostics.OutboxStateKey && Equals(t.Value, state)) &&
                v.Tags.Any(t => t.Key == OrcaCoreDiagnostics.ProviderNameKey && Equals(t.Value, statistics.ProviderName)) &&
                v.Tags.Any(t => t.Key == OrcaCoreDiagnostics.QueueLaneKey && Equals(t.Value, OrcaCoreDiagnostics.ExternalOutboxQueueLane)));
            Assert.Single(values, v => v.Name == OrcaCoreMetrics.OutboxPending && v.Value == aggregateCounts[i] &&
                v.Tags.Length == 1 &&
                v.Tags.Any(t => t.Key == OrcaCoreDiagnostics.OutboxStateKey && Equals(t.Value, state)));
        }
        Assert.Contains(values, v => v.Name == OrcaCoreMetrics.StreamEvents && v.Value == 10);
        Assert.Contains(values, v => v.Name == OrcaCoreMetrics.CheckpointsCount && v.Value == 4);
        Assert.Contains(values, v => v.Name == OrcaCoreMetrics.CheckpointsLag && v.Value == p.CheckpointLag);

        Assert.Equal(0, p.StuckDagRunCount);
        var staleObservation = new WorkflowOperatorStatisticsRequest(DateTimeOffset.UtcNow.AddMinutes(2), TimeSpan.FromMinutes(1));
        await operational.RefreshStuckStateAsync(staleObservation, token);
        var stuck = await operational.GetOperatorStatisticsAsync(token);
        Assert.Equal(4, stuck.Pressure.ActiveDagRunCount);
        Assert.Equal(4, stuck.Pressure.StuckDagRunCount);
        AssertGauges(stuck);
        var scoped = Assert.IsAssignableFrom<IHostedOperatorStatistics>(operational);
        var longThreshold = new WorkflowOperatorStatisticsRequest(staleObservation.ObservedAt, TimeSpan.FromDays(3650));
        Assert.Equal(0, (await scoped.ObserveAsync(longThreshold, token)).Pressure.StuckDagRunCount);
        Assert.Equal(4, (await scoped.ObserveAsync(staleObservation, token)).Pressure.StuckDagRunCount);
        Assert.Equal(4, (await operational.GetOperatorStatisticsAsync(token)).Pressure.StuckDagRunCount);

        var progressing = await FacadeReadAsync(store, runIds.First(), token);
        Assert.Equal(DagNodeStateV1.Ready, progressing.Nodes[1].State);
        var nextTurn = await store.AcquireDagRunLeaseAsync(Request(progressing.RunId), token);
        Assert.Equal(DagRunLeaseOutcomeV1.Granted, nextTurn.Outcome);
        var nextFence = nextTurn.Fence!;
        Assert.True((await store.AppendAsync(Admit(progressing, nextFence, ordinal: 1), token)).IsSuccess);
        Assert.Equal(DagRunLeaseOutcomeV1.Released, (await store.ReleaseDagRunLeaseAsync(nextFence, token)).Outcome);
        var afterProgress = await operational.GetOperatorStatisticsAsync(token);
        Assert.Equal(3, afterProgress.Pressure.StuckDagRunCount);

        // Another refresh uses the same stale cutoff. The progressing run now has
        // only authorized children, so it stays clear even at that cutoff.
        await operational.RefreshStuckStateAsync(staleObservation, token);
        var refreshed = await operational.GetOperatorStatisticsAsync(token);
        Assert.Equal(4, refreshed.Pressure.ActiveDagRunCount);
        Assert.Equal(3, refreshed.Pressure.StuckDagRunCount);
        Assert.Equal(9, refreshed.Pressure.DagRunStreamEventCount);
        Assert.Equal(4, refreshed.Pressure.DagRunCheckpointCount);
        Assert.Equal(0, refreshed.Pressure.DagRunCheckpointLag);
        AssertGauges(refreshed);
    }
}
