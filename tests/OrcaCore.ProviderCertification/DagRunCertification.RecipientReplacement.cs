using System.Text.Json;
using AwesomeAssertions;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Abstractions.Providers.Dag;

namespace OrcaCore.ProviderCertification;

public static partial class DagRunCertification
{
    public static async Task ObserverRecipientReplacementAsync(IWorkflowEventStore writer, IWorkflowEventStore reader,
        Func<DateTimeOffset> now, Action<TimeSpan> advance, CancellationToken token)
    {
        var run = await WakeRun.CreateAsync(writer, 3, token);
        var a = run.Subscription;
        var b = a with { RecipientHostId = Guid.NewGuid(), AfterVersion = new(2) };
        var outbox = (IWorkflowOutboxStore)reader;
        // Claim expiry and observer pruning share the controlled native instant.
        EventStoreCertificationTests.SetClaimClock(outbox, now);
        var operations = (IWorkflowOperationalStore)reader;
        var starts = new List<OutboxWrite>();
        var stream = WorkflowStreamId.ForDagRun(run.Head.RunId);

        async Task NextAsync()
        {
            var batch = await run.PrepareAsync(token);
            starts.AddRange(batch.OutboxRecords.Where(w => w.Kind == "dag-child-start-v1"));
            await run.CommitAsync(batch, token);
        }

        OutboxClaimRequest RequestFor(Guid recipient) => new(1000, now(), TimeSpan.FromSeconds(10))
        {
            KindSelector = OutboxKindSelector.Including(["dag-run-ready-v1"]), RecipientHostId = recipient
        };

        async Task<OutboxWrite> ClaimAsync(Guid recipient, long version)
        {
            var rows = await outbox.ClaimAsync(RequestFor(recipient), token);
            var wake = rows.Single(w => w.DagRunSubscriptionId == a.SubscriptionId);
            wake.RecipientHostId.Should().Be(recipient);
            wake.DagRunOwner.Should().Be(run.Head.RunId);
            wake.DispatchAttempt.Should().BeGreaterThan(0);
            using var payload = JsonDocument.Parse(wake.Payload);
            var root = payload.RootElement;
            root.EnumerateObject().Should().HaveCount(3);
            root.GetProperty("runId").GetGuid().Should().Be(run.Head.RunId);
            root.GetProperty("subscriptionId").GetGuid().Should().Be(a.SubscriptionId);
            root.GetProperty("version").GetInt64().Should().Be(version);
            return wake;
        }

        async Task ConflictAsync()
        {
            var action = async () => await reader.SubscribeDagRunAsync(b, token);
            await action.Should().ThrowAsync<InvalidDataException>().WithMessage("DAG_INTEGRITY_CONFLICT:*");
        }

        async Task AssertHeadUnchangedAsync(byte[] checkpoint, string tail)
        {
            (await reader.LoadDagRunCheckpointAsync(stream, token)).Value.StreamVersion.Should().Be(run.Head.StreamVersion);
            (await reader.LoadDagRunCheckpointAsync(stream, token)).Value.Payload.Should().Equal(checkpoint);
            JsonSerializer.Serialize(await reader.LoadDagRunTailAsync(stream, StreamVersion.Empty, token), Json)
                .Should().Be(tail);
        }

        await NextAsync();
        var old = await ClaimAsync(a.RecipientHostId, 2);
        var before = (await reader.LoadDagRunCheckpointAsync(stream, token)).Value.Payload.ToArray();
        var tail = JsonSerializer.Serialize(await reader.LoadDagRunTailAsync(stream, StreamVersion.Empty, token), Json);
        await ConflictAsync();
        await writer.UnsubscribeDagRunAsync(a.SubscriptionId, a.RecipientHostId, token);
        var retained = (await operations.GetOperatorStatisticsAsync(token)).Pressure;
        retained.ActiveDagObserverCount.Should().Be(0);
        retained.ExpiredDagObserverCount.Should().Be(1);
        retained.DagObserverClaimedCount.Should().Be(1);
        (await writer.PruneExpiredDagRunObserversAsync(100, token)).Should().Be(0,
            "the live A claim must retain the registration even after unsubscribe");
        var retainedState = await outbox.GetStateAsync(old.OutboxRecordId, token);
        retainedState.HasValue.Should().BeTrue("the live A claim must survive unsubscribe and prune");
        retainedState.Value.Should().Be(OutboxRecordState.Claimed);
        await ConflictAsync();
        await AssertHeadUnchangedAsync(before, tail);

        // ClaimAsync requested ten seconds from this exact controlled native time.
        advance(TimeSpan.FromSeconds(11));
        (await writer.PruneExpiredDagRunObserversAsync(100, token)).Should().Be(1);
        (await outbox.GetStateAsync(old.OutboxRecordId, token)).HasValue.Should().BeFalse();
        await AssertHeadUnchangedAsync(before, tail);
        (await reader.SubscribeDagRunAsync(b, token)).Outcome.Should().Be(DagRunSubscribeOutcomeV1.Subscribed);

        await NextAsync();
        var replacement = await ClaimAsync(b.RecipientHostId, 3);
        replacement.OutboxRecordId.Should().NotBe(old.OutboxRecordId);
        before = (await reader.LoadDagRunCheckpointAsync(stream, token)).Value.Payload.ToArray();
        tail = JsonSerializer.Serialize(await reader.LoadDagRunTailAsync(stream, StreamVersion.Empty, token), Json);
        var pressure = (await operations.GetOperatorStatisticsAsync(token)).Pressure;
        pressure.ActiveDagObserverCount.Should().Be(1);
        pressure.DagObserverClaimedCount.Should().Be(1);
        await writer.UnsubscribeDagRunAsync(a.SubscriptionId, a.RecipientHostId, token);
        await AssertFencedAsync(outbox, old, token);
        (await operations.GetOperatorStatisticsAsync(token)).Pressure.Should().Be(pressure,
            "late A cleanup cannot expire B's active registration or touch B's claim");
        (await outbox.GetStateAsync(replacement.OutboxRecordId, token)).Value.Should().Be(OutboxRecordState.Claimed);
        (await outbox.ClaimAsync(RequestFor(a.RecipientHostId), token)).Should()
            .NotContain(w => w.DagRunSubscriptionId == a.SubscriptionId);
        (await outbox.ClaimAsync(RequestFor(b.RecipientHostId), token)).Should()
            .NotContain(w => w.DagRunSubscriptionId == b.SubscriptionId, "B's existing claim is still live");
        await AssertHeadUnchangedAsync(before, tail);
        (await outbox.ReleaseAsync(replacement.OutboxRecordId, replacement.DispatchAttempt, token)).Should().BeTrue();
        var reread = await ClaimAsync(b.RecipientHostId, 3);
        reread.OutboxRecordId.Should().Be(replacement.OutboxRecordId);
        reread.Payload.Should().Equal(replacement.Payload);
        reread.DispatchAttempt.Should().Be(replacement.DispatchAttempt + 1);
        await AssertFencedAsync(outbox, replacement, token);
        (await outbox.MarkAsync(reread.OutboxRecordId, reread.DispatchAttempt,
            OutboxRecordState.Dispatched, token)).Should().BeTrue();

        await NextAsync();
        (await outbox.ClaimAsync(RequestFor(a.RecipientHostId), token)).Should()
            .NotContain(w => w.DagRunSubscriptionId == a.SubscriptionId, "pending B delivery cannot route to A");
        var fresh = await ClaimAsync(b.RecipientHostId, 4);
        fresh.OutboxRecordId.Should().NotBe(replacement.OutboxRecordId).And.NotBe(old.OutboxRecordId);
        (await operations.GetOperatorStatisticsAsync(token)).Pressure.ActiveDagObserverCount.Should().Be(1);
        var business = await outbox.ClaimAsync(new OutboxClaimRequest(1000, now(), TimeSpan.FromSeconds(10))
            { KindSelector = OutboxKindSelector.Including(["dag-child-start-v1"]) }, token);
        business.Select(w => w.OutboxRecordId).Should().BeEquivalentTo(starts.Select(w => w.OutboxRecordId));
        business.Should().HaveCount(3);
        foreach (var expected in starts)
        {
            var actual = business.Single(w => w.OutboxRecordId == expected.OutboxRecordId);
            actual.DagRunOwner.Should().Be(run.Head.RunId);
            actual.Payload.Should().Equal(expected.Payload);
        }
        (await reader.LoadDagRunCheckpointAsync(stream, token)).Value.StreamVersion.Should().Be(new StreamVersion(4));
        Xunit.TestContext.Current.TestOutputHelper!.WriteLine(JsonSerializer.Serialize(new
        {
            run.Head.RunId, a.SubscriptionId, oldRecipient = a.RecipientHostId, newRecipient = b.RecipientHostId,
            oldNotice = old.OutboxRecordId.ToString(), replacementNotice = replacement.OutboxRecordId.ToString(),
            freshNotice = fresh.OutboxRecordId.ToString(), originalAttempt = replacement.DispatchAttempt,
            rereadAttempt = reread.DispatchAttempt, rereadPayload = Convert.ToHexString(reread.Payload),
            nativeClockAfterExpiry = now(), childStartIds = starts.Select(w => w.OutboxRecordId.ToString()).ToArray()
        }));
    }
}
