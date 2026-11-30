using System.Data.Common;
using AwesomeAssertions;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    public static async Task VerifySubscriptionExpiryOnlyAsync(IWorkflowEventStore store, DbConnection monitor,
        string subscriptions, DateTimeOffset start, Action<TimeSpan> advance, CancellationToken token)
    {
        var run = Initial();
        (await store.AppendAsync(Creation(run), token)).IsSuccess.Should().BeTrue();
        var sub = new DagRunSubscriptionV1(Guid.NewGuid(), Guid.NewGuid(), run.RunId, run.StreamVersion, TimeSpan.FromSeconds(30));
        var foreignRecipient = Guid.NewGuid();
        var ops = (IWorkflowOperationalStore)store;
        await monitor.OpenAsync(token);

        async Task AssertCommittedRow(DateTimeOffset expiry)
        {
            // A dedicated physical session verifies all persisted fields after the writer's transaction.
            await using var query = monitor.CreateCommand();
            query.CommandText = $"select after_version from {subscriptions} where subscription_id=@id " +
                "and run_id=@run and recipient_host_id=@recipient and lease_expires_at=@expiry";
            Parameter(query, "id", sub.SubscriptionId);
            Parameter(query, "run", sub.RunId);
            Parameter(query, "recipient", sub.RecipientHostId);
            Parameter(query, "expiry", expiry);
            (await query.ExecuteScalarAsync(token)).Should().Be(run.StreamVersion.Value);
        }

        async Task Subscribe(DagRunSubscriptionV1 renewal)
        {
            var result = await store.SubscribeDagRunAsync(renewal, token);
            result.Outcome.Should().Be(DagRunSubscribeOutcomeV1.Subscribed);
            result.CurrentVersion.Should().Be(run.StreamVersion);
        }

        await Subscribe(sub);
        await AssertCommittedRow(start.AddSeconds(30));
        await Subscribe(sub); // Same cursor, duration and absolute expiry at this frozen instant.
        await AssertCommittedRow(start.AddSeconds(30));

        advance(TimeSpan.FromSeconds(2));
        await Subscribe(sub); // Same requested duration renews the absolute expiry.
        await AssertCommittedRow(start.AddSeconds(32));
        var renewal = sub with { LeaseDuration = TimeSpan.FromSeconds(9) };
        await Subscribe(renewal); // The unchanged cursor is not sufficient to skip this write.
        var renewedExpiry = start.AddSeconds(11);
        await AssertCommittedRow(renewedExpiry);

        Func<Task> steal = () => store.SubscribeDagRunAsync(renewal with { RecipientHostId = foreignRecipient }, token);
        await steal.Should().ThrowAsync<InvalidDataException>().WithMessage("*DAG_INTEGRITY_CONFLICT*");
        await store.UnsubscribeDagRunAsync(sub.SubscriptionId, foreignRecipient, token);
        await AssertCommittedRow(renewedExpiry);
        (await ops.GetOperatorStatisticsAsync(token)).Pressure.ActiveDagObserverCount.Should().Be(1);

        // No wake has been produced or claimed. Correct unsubscribe expires and prunes the row.
        await store.UnsubscribeDagRunAsync(sub.SubscriptionId, sub.RecipientHostId, token);
        await using var remaining = monitor.CreateCommand();
        remaining.CommandText = $"select subscription_id from {subscriptions} where subscription_id=@id";
        Parameter(remaining, "id", sub.SubscriptionId);
        (await remaining.ExecuteScalarAsync(token)).Should().BeNull();
        (await ops.GetOperatorStatisticsAsync(token)).Pressure.ActiveDagObserverCount.Should().Be(0);
    }
}
