using System.Diagnostics;
using System.Text.Json;
using AwesomeAssertions;
using OrcaCore.Abstractions.Durable.Dag;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    private sealed record Cost(string Operation, double ElapsedMs, int? Updates, int? Rows,
        int? UnchangedRows, double? UpdateMs, double? OwnedMs);

    public static async Task MeasureObserverCostAsync(IWorkflowEventStore writer, IWorkflowEventStore reader,
        int observers, bool drainPeers, bool terminal, string provider, DateTimeOffset now,
        Func<DagRunSubscriptionV1, Guid, int, CancellationToken, Task> seed, CancellationToken token)
    {
        var samples = new List<Cost>();
        async Task<T> Measure<T>(string name, Func<Task<T>> operation)
        {
            using var activity = new Activity("observer-cost").Start();
            var start = Stopwatch.GetTimestamp();
            var result = await operation();
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            samples.Add(new Cost(name, elapsed, (int?)activity.GetCustomProperty("updates"),
                (int?)activity.GetCustomProperty("rows"), (int?)activity.GetCustomProperty("unchanged"),
                (double?)activity.GetCustomProperty("updateMs"), (double?)activity.GetCustomProperty("ownedMs")));
            return result;
        }

        var repeats = terminal ? 0 : 20;
        var run = Initial();
        var nodes = Enumerable.Range(0, repeats + 1).Select(i =>
            run.Graph.Nodes[0] with { Ordinal = i, NodeId = $"node-{i}" }).ToArray();
        run = run with { Graph = run.Graph with { Nodes = nodes },
            Nodes = nodes.Select(n => run.Nodes[0] with { Ordinal = n.Ordinal }).ToArray() };
        (await writer.AppendAsync(Creation(run), token)).IsSuccess.Should().BeTrue();
        var slow = new DagRunSubscriptionV1(Guid.NewGuid(), Guid.NewGuid(), run.RunId, run.StreamVersion,
            TimeSpan.FromSeconds(30));
        var peers = Guid.NewGuid();
        if (observers > 0)
        {
            (await writer.SubscribeDagRunAsync(slow, token)).Outcome.Should().Be(DagRunSubscribeOutcomeV1.Subscribed);
            await seed(slow, peers, observers - 1, token);
        }
        var stats = (IWorkflowOperationalStore)writer;
        var outbox = (IWorkflowOutboxStore)reader;
        (await stats.GetOperatorStatisticsAsync(token)).Pressure.ActiveDagObserverCount.Should().Be(observers);
        long pending = 0;
        OutboxClaimRequest Claim(Guid recipient) => new(1000, now, TimeSpan.FromSeconds(10))
        {
            KindSelector = OutboxKindSelector.Including(["dag-run-ready-v1"]), RecipientHostId = recipient
        };

        for (var i = 0; i <= repeats; i++)
        {
            var acquired = await Measure("acquire", () => writer.AcquireDagRunLeaseAsync(Request(run.RunId), token));
            var fence = acquired.Fence ?? throw new InvalidOperationException($"Acquire failed: {acquired}");
            var batch = Admit(run, fence, ordinal: i);
            (await Measure(i == 0 ? "first" : "repeat", () => writer.AppendAsync(batch, token))).IsSuccess.Should().BeTrue();
            (await Measure("release", () => writer.ReleaseDagRunLeaseAsync(fence, token))).Outcome.Should().Be(DagRunLeaseOutcomeV1.Released);
            run = Snapshot(batch);
            if (drainPeers)
            {
                var claims = await outbox.ClaimAsync(Claim(peers), token);
                claims.Where(w => w.DagRunSubscriptionId.HasValue).Should().HaveCount(observers - 1);
                foreach (var notice in claims)
                {
                    if (notice.DagRunSubscriptionId.HasValue)
                        notice.RecipientHostId.Should().Be(peers);
                    (await outbox.MarkAsync(notice.OutboxRecordId, notice.DispatchAttempt, OutboxRecordState.Dispatched, token))
                        .Should().BeTrue();
                }
            }
            var pressure = (await stats.GetOperatorStatisticsAsync(token)).Pressure;
            pending = pressure.DagObserverPendingCount;
            pending.Should().Be(drainPeers ? 1 : observers);
            pressure.DagObserverClaimedCount.Should().Be(0);
        }

        if (terminal)
        {
            var acquired = await writer.AcquireDagRunLeaseAsync(Request(run.RunId) with { Purpose = DagRunLeasePurposeV1.ChildJoin }, token);
            var time = run.UpdatedAt.AddTicks(1);
            var node = run.Nodes[0] with { State = DagNodeStateV1.Succeeded, CompletedAt = time };
            var end = run with { StreamVersion = new(4), State = DagRunStateV1.Succeeded, CompletedAt = time,
                UpdatedAt = time, Nodes = [node] };
            var op = Guid.NewGuid();
            var joined = new DagRunRecordV1(1, DagRunRecordKindV1.ChildJoined, run.RunId, op, new(3),
                DagRunStateV1.Running, null, [new(0, node.State, node.ChildInstanceId, null, null, null,
                    node.ReadyAt, node.StartedAt, time)], time, null);
            var finished = new DagRunRecordV1(1, DagRunRecordKindV1.Terminal, run.RunId, op, new(4),
                DagRunStateV1.Succeeded, null, [], time, time);
            var batch = Batch(end, [joined, finished], acquired.Fence!, []);
            (await Measure("terminal", () => writer.AppendAsync(batch, token))).IsSuccess.Should().BeTrue();
            if (observers > 0)
            {
                var seen = await Measure("recipientClaimAndRead", async () =>
                {
                    var claims = await outbox.ClaimAsync(Claim(slow.RecipientHostId), token);
                    var hint = claims.Single(r => r.DagRunSubscriptionId == slow.SubscriptionId);
                    using var json = JsonDocument.Parse(hint.Payload);
                    json.RootElement.GetProperty("version").GetInt64().Should().Be(2);
                    return (await reader.LoadDagRunCheckpointAsync(batch.StreamId, token)).Value.StreamVersion.Value;
                });
                seen.Should().Be(4);
            }
            else
                (await reader.LoadDagRunCheckpointAsync(batch.StreamId, token)).Value.StreamVersion.Value.Should().Be(4);
        }

        var row = new { provider, observers, drainPeers, terminal, pending, samples };
        await File.AppendAllTextAsync(Environment.GetEnvironmentVariable("ORCA_COST_OUTPUT")!,
            JsonSerializer.Serialize(row) + Environment.NewLine, token);
    }
}
