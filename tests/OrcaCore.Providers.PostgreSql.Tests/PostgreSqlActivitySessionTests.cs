using System.Diagnostics;
using Npgsql;
using OrcaCore.Abstractions.Ids;
using OrcaCore.TestSupport;
using Testcontainers.PostgreSql;
using Xunit;

namespace OrcaCore.Providers.PostgreSql.Tests;

[Trait(Traits.Container, "PostgreSql")]
public sealed class PostgreSqlActivitySessionTests
{
    [Fact]
    public async Task Issue90_ActiveSessionLossFencesEveryOwnerAndLateDisposalCannotUnlockReplacement()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(40));
        var ct = limit.Token;
        await using var db = new PostgreSqlBuilder("postgres:17-alpine").Build();
        await db.StartAsync(ct);
        var connection = db.GetConnectionString();
        await using var store = new PostgreSqlWorkflowStore(connection);
        await store.InitializeAsync(ct);
        await using var observer = new NpgsqlConnection(connection);
        await observer.OpenAsync(ct);
        var options = new NpgsqlConnectionStringBuilder(connection) { ApplicationName = "activity-owner" };
        await using var owner = new PostgreSqlStepActivity(options.ConnectionString);
        await using var peer = new PostgreSqlStepActivity(connection);
        var first = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var second = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var lostFirst = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lostSecond = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var a = await owner.TryEnterAsync(first, e => lostFirst.TrySetResult(e), ct);
        await using var b = await owner.TryEnterAsync(second, e => lostSecond.TrySetResult(e), ct);
        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.Null(await peer.TryEnterAsync(first, _ => { }, ct));
        Assert.Null(await peer.TryEnterAsync(second, _ => { }, ct));

        await using var kill = new NpgsqlCommand("""
            select pg_terminate_backend(pid, 3000)
            from pg_stat_activity where datname = current_database() and application_name = 'activity-owner'
            """, observer);
        Assert.True((bool?)await kill.ExecuteScalarAsync(ct));
        var failure = await lostFirst.Task.WaitAsync(ct);
        Assert.IsAssignableFrom<NpgsqlException>(failure);
        Assert.Same(failure, await lostSecond.Task.WaitAsync(ct));

        await using var replacement = await owner.TryEnterAsync(first, _ => { }, ct);
        Assert.NotNull(replacement);
        await a.DisposeAsync();
        await b.DisposeAsync();
        Assert.Null(await peer.TryEnterAsync(first, _ => { }, ct));
        await using var other = await peer.TryEnterAsync(second, _ => { }, ct);
        Assert.NotNull(other);
        await owner.DisposeAsync();
        // Closing the client can precede server-side release of its session locks.
        // Only the post-disposal acquisition may wait. Live-owner exclusion above is immediate.
        var releaseTimeout = TimeSpan.FromSeconds(3);
        var pollInterval = TimeSpan.FromMilliseconds(10);
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            await using var released = await peer.TryEnterAsync(first, _ => { }, ct);
            if (released is not null) break;
            Assert.True(elapsed.Elapsed < releaseTimeout,
                $"Peer could not acquire {first} within {releaseTimeout} of owner disposal.");
            await Task.Delay(pollInterval, TimeProvider.System, ct);
        }
    }
}
