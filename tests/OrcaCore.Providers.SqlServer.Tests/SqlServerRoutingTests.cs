using Microsoft.Data.SqlClient;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerRoutingTests(SqlServerContainerFixture database)
{
    private static InboxMatchRequest Match(string correlation) =>
        new(InstanceId.Parse(Guid.NewGuid().ToString()), DefinitionId.New(), EventName.Create("paid"), EventContractVersion.Initial,
            CorrelationId.Create(correlation));

    private static InboxAcceptance Message(string key, InboxMatchRequest? match = null) =>
        new(new()
        {
            EventId = EventId.Create(key), EventName = "paid", EventContractVersion = 1, PayloadSchemaDigest = "wire",
            Payload = "42"u8.ToArray(), PayloadContentType = "application/json",
            CorrelationId = match?.CorrelationId ?? CorrelationId.Create(key), OccurredAt = DateTimeOffset.UnixEpoch,
            Route = new() { Kind = match is null ? "subscriptions" : InboxRouteKinds.Correlation, DefinitionId = match?.DefinitionId }
        }, key, DateTimeOffset.UnixEpoch);

    private static async Task<SqlServerWorkflowStore> OpenAsync(string connection, string schema, CancellationToken token)
    {
        var documents = new SqlServerStateDocumentStore(connection, schema);
        await documents.InitializeAsync(token);
        return new(documents, TimeProvider.System);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MatchSnapshot_OnlyWaitsForMatchingRoute(bool shared)
    {
        var token = TestContext.Current.CancellationToken;
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var barrier = new SqlServerTransactionBarrier(database.ConnectionString, schema);
        var writer = await OpenAsync(barrier.Writer, schema, token);
        var peer = await OpenAsync(barrier.Peer, schema, token);
        var match = Match("a");
        var request = shared ? match : Match("b");
        var batch = new ProviderCommitBatch
        {
            StreamId = new(match.InstanceId), ExpectedVersion = StreamVersion.Empty,
            InboxRouteMutations = [new(match.Routes[1], 0)]
        };
        var (write, result, wait) = await barrier.RunAsync(SqlServerTransactionBarrier.Phase.AuthorityInsert,
            () => writer.AppendAsync(batch, token), () => peer.GetMatchSnapshotAsync(request, token), token);
        Assert.True(write.IsSuccess);
        Assert.Equal(shared, wait is not null);
        Assert.Equal(shared ? 1 : 0, result.RouteRevisions.Single(r => r.Route == request.Routes[1]).Revision);
    }

    [Fact]
    public async Task ImplicitPoisonAndSnapshot_SerializeOnTheStoredRoute()
    {
        var token = TestContext.Current.CancellationToken;
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var barrier = new SqlServerTransactionBarrier(database.ConnectionString, schema);
        var writer = await OpenAsync(barrier.Writer, schema, token);
        var peer = await OpenAsync(barrier.Peer, schema, token);
        var request = Match("poison");
        var accepted = await writer.AcceptAsync(Message("poison", request), token);
        var batch = new ProviderCommitBatch
        {
            StreamId = new(request.InstanceId), ExpectedVersion = StreamVersion.Empty,
            InboxOperations = [new(accepted.Record!.EventId, InboxRecordState.Poisoned)
                { ExpectedState = InboxRecordState.Received, TargetInstanceId = request.InstanceId }]
        };
        var (write, result, wait) = await barrier.RunAsync(SqlServerTransactionBarrier.Phase.AuthorityInsert,
            () => writer.AppendAsync(batch, token), () => peer.GetMatchSnapshotAsync(request, token), token);
        Assert.True(write.IsSuccess);
        Assert.NotNull(wait);
        Assert.Null(result.PendingEvent);
        Assert.Equal(2, result.RouteRevisions.Single(r => r.Route == request.Routes[1]).Revision);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Acceptance_OnlyWaitsForMatchingRoute(bool shared)
    {
        var token = TestContext.Current.CancellationToken;
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var barrier = new SqlServerTransactionBarrier(database.ConnectionString, schema);
        var writer = await OpenAsync(barrier.Writer, schema, token);
        var peer = await OpenAsync(barrier.Peer, schema, token);
        var first = Match("first");
        var other = shared ? first : Match("second");
        var batch = new ProviderCommitBatch
        {
            StreamId = new(first.InstanceId), ExpectedVersion = StreamVersion.Empty,
            InboxRouteMutations = [new(first.Routes[1], 0)]
        };
        var (write, admission, wait) = await barrier.RunAsync(SqlServerTransactionBarrier.Phase.AuthorityInsert,
            () => writer.AppendAsync(batch, token), () => peer.AcceptAsync(Message("event", other), token), token);
        Assert.True(write.IsSuccess);
        Assert.Equal(InboxAcceptanceCommitDisposition.Accepted, admission.Disposition);
        Assert.Equal(shared, wait is not null);
        var snapshot = await writer.GetMatchSnapshotAsync(other, token);
        Assert.Equal(admission.Record!.EventId, snapshot.PendingEvent!.EventId);
        Assert.Equal(shared ? 2 : 1, snapshot.RouteRevisions.Single(r => r.Route == other.Routes[1]).Revision);
    }

    [Fact]
    public async Task ApplyExistingEvents_DoesNotReserveAcceptanceCounter()
    {
        var token = TestContext.Current.CancellationToken;
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var barrier = new SqlServerTransactionBarrier(database.ConnectionString, schema);
        var writer = await OpenAsync(barrier.Writer, schema, token);
        var peer = await OpenAsync(barrier.Peer, schema, token);
        async Task<ProviderCommitBatch> ApplyAsync(string key)
        {
            var request = Match(key);
            var accepted = await writer.AcceptAsync(Message(key, request), token);
            Assert.Equal(InboxAcceptanceCommitDisposition.Accepted, accepted.Disposition);
            return new()
            {
                StreamId = new(request.InstanceId), ExpectedVersion = StreamVersion.Empty,
                InboxRouteMutations = [new(request.Routes[1], 1)],
                InboxOperations = [new(accepted.Record!.EventId, InboxRecordState.Applied)
                    { ExpectedState = InboxRecordState.Received, TargetInstanceId = request.InstanceId }]
            };
        }
        var a = await ApplyAsync("first");
        var b = await ApplyAsync("second");
        var (first, second, wait) = await barrier.RunAsync(SqlServerTransactionBarrier.Phase.AuthorityInsert,
            () => writer.AppendAsync(a, token), () => peer.AppendAsync(b, token), token);
        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);
        Assert.Null(wait);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SubscriptionFanout_RejectsMissingOrSpuriousMember(bool ghost)
    {
        var token = TestContext.Current.CancellationToken;
        var schema = SqlServerContainerFixture.CreateSchemaName();
        var store = await OpenAsync(database.ConnectionString, schema, token);
        var instance = InstanceId.Parse(Guid.NewGuid().ToString());
        var interest = new DurableSubscription("invoices", null, "binding", [new("paid", 1, "wire", "payment")]);
        var payload = WorkflowRecord.Json(new { instance, definition = DefinitionId.New(), interests = new[] { interest } });
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync(token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            insert [{schema}].orcacore_workflow_records(family,key_digest,key_text,instance_id,payload_json)
            values('subscription',hashbytes('SHA2_256',@key),@key,@id,@payload);
            insert [{schema}].orcacore_subscription_members(instance_id,ordinal,event_name,version,correlation,lookup_digest)
            values(@id,0,N'paid',1,null,convert(binary(32),@hash,2));
            """;
        command.Parameters.AddWithValue("@key", instance.Value.ToString("D"));
        command.Parameters.AddWithValue("@id", instance.Value);
        command.Parameters.AddWithValue("@payload", payload);
        command.Parameters.AddWithValue("@hash", SqlServerWorkflowRecords.MemberDigest("paid", 1, null));
        await command.ExecuteNonQueryAsync(token);
        var accepted = await store.AcceptAsync(Message("initial"), token);
        Assert.Equal(instance, Assert.Single(accepted.DefinitionFanoutTargets));
        command.CommandText = ghost
            ? $"insert [{schema}].orcacore_subscription_members select newid(),ordinal,event_name,version,correlation,lookup_digest from [{schema}].orcacore_subscription_members"
            : $"delete [{schema}].orcacore_subscription_members where instance_id=@id";
        await command.ExecuteNonQueryAsync(token);
        var damaged = Message("damaged");
        await Assert.ThrowsAsync<InvalidDataException>(() => store.AcceptAsync(damaged, token));
        Assert.False((await store.GetByEventIdAsync(damaged.Envelope.EventId, token)).HasValue);
    }
}
