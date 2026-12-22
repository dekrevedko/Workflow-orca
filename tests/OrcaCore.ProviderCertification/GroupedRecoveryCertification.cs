using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.InMemory;
using Xunit;

namespace OrcaCore.ProviderCertification;

// AC-685. The marker carries no record, attempt or grant. Replacement must recover
// entirely from the database. The parent's seed is used only as a test oracle.
public static class GroupedRecoveryCertification
{
    private const string Connection = "ORCA_GROUPED_CONNECTION";
    private const string Schema = "ORCA_GROUPED_SCHEMA";
    private const string Marker = "ORCA_GROUPED_MARKER";
    private const string Partial = "ORCA_GROUPED_PARTIAL";
    private const string Plan = "billing/v1";
    private static readonly DateTimeOffset Start = ProviderNativeFaultCertification.Now;
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(1);
    public static bool IsWorker => Environment.GetEnvironmentVariable(Marker) is not null;

    public static async Task RunAsync(bool partial, string connection, Type worker,
        Func<string, string, IServiceCollection> services,
        Func<string, CancellationToken, Task>? createSchema = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(1));
        var token = deadline.Token;
        var schema = "orcacore_" + Guid.CreateVersion7().ToString("N");
        if (createSchema is not null) await createSchema(schema, token);
        ProviderCommitBatch batch;
        await using (var seed = services(connection, schema).BuildServiceProvider())
        {
            await Assert.Single(seed.GetServices<IHostedService>()).StartAsync(token);
            batch = await SeedAsync(seed, token);
        }

        var ready = Path.Combine(Path.GetTempPath(), schema + ".ready");
        var command = new ProcessStartInfo("dotnet")
        {
            CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in new[] { worker.Assembly.Location, "-explicit", "only", "-method", worker.FullName + ".RunWorker" })
            command.ArgumentList.Add(arg);
        command.Environment[Connection] = connection;
        command.Environment[Schema] = schema;
        command.Environment[Marker] = ready;
        command.Environment[Partial] = partial.ToString();
        using var child = Process.Start(command) ?? throw new InvalidOperationException("Cannot launch claimant.");
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        try
        {
            while (!File.Exists(ready))
            {
                if (child.HasExited)
                    throw new InvalidOperationException($"Claimant exited before interruption. {await stdout} {await stderr}");
                await Task.Delay(TimeSpan.FromMilliseconds(25), TimeProvider.System, token);
            }
            Assert.False(child.HasExited);
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(token);
            Assert.NotEqual(0, child.ExitCode);
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(CancellationToken.None);
            File.Delete(ready);
        }

        await using var replacement = services(connection, schema).BuildServiceProvider();
        await RecoverAsync(replacement, batch, partial, token);
    }

    public static async Task WorkerAsync(Func<string, string, IServiceCollection> services)
    {
        var token = TestContext.Current.CancellationToken;
        await using var root = services(Environment.GetEnvironmentVariable(Connection)!,
            Environment.GetEnvironmentVariable(Schema)!).BuildServiceProvider();
        await ClaimAsync(root, bool.Parse(Environment.GetEnvironmentVariable(Partial)!), token);
        File.Create(Environment.GetEnvironmentVariable(Marker)!).Dispose();
        await Task.Delay(TimeSpan.FromMinutes(2), TimeProvider.System, token);
        throw new TimeoutException("Claimant was never interrupted.");
    }

    public static async Task SameStoreAsync(bool partial, CancellationToken token)
    {
        await using var root = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider().BuildServiceProvider();
        var batch = await SeedAsync(root, token);
        await ClaimAsync(root, partial, token);
        await RecoverAsync(root, batch, partial, token);
    }

    private static async Task<ProviderCommitBatch> SeedAsync(IServiceProvider root, CancellationToken token)
    {
        EventStoreCertificationTests.SetClaimClock(root.GetRequiredService<IWorkflowOutboxStore>(), () => Start);
        var id = InstanceId.Parse(Guid.CreateVersion7().ToString());
        var payload = new DurableContinuationSignal { InstanceId = id, OccurredAt = Start }.Serialize();
        OutboxWrite Wake() => new(OutboxRecordId.New(), OutboxKinds.Continue, payload);
        var batch = GroupedContinuationProbe.Batch(id, Plan, Wake(), Wake(), Wake(), Wake());
        Assert.True((await root.GetRequiredService<IWorkflowEventStore>().AppendAsync(batch, token)).IsSuccess);
        return batch;
    }

    private static OutboxClaimRequest Request(IServiceProvider root) =>
        GroupedContinuationProbe.Request(root, Plan, 1, 2, 3, 3) with { LeaseDuration = Lease };

    private static async Task ClaimAsync(IServiceProvider root, bool partial, CancellationToken token)
    {
        var store = root.GetRequiredService<IWorkflowOutboxStore>();
        Assert.IsAssignableFrom<IGroupedContinuationClaims>(store);
        EventStoreCertificationTests.SetClaimClock(store, () => Start);
        var group = await store.ClaimAsync(Request(root), token);
        Assert.Equal(3, group.Count);
        Assert.All(group, item => Assert.Equal(1, item.DispatchAttempt));
        var stream = Assert.Single(group.Select(item => item.ClaimedStreamId!.Value).Distinct());
        if (!partial) return; // The response never reaches a dispatcher.
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(root.GetRequiredService<IWorkflowEventStore>());
        Assert.NotNull(await authority.UpdateAuthorityAsync(stream, (row, now) =>
            row.Take(Guid.NewGuid(), "billing", now, InstanceControl.None, driving: true), token));
        Assert.True(await store.MarkAsync(group[0].OutboxRecordId, 1, OutboxRecordState.Dispatched, token));
    }

    private static async Task RecoverAsync(IServiceProvider root, ProviderCommitBatch batch, bool partial, CancellationToken token)
    {
        var store = root.GetRequiredService<IWorkflowOutboxStore>();
        var authority = Assert.IsAssignableFrom<IInstanceAuthorityStore>(root.GetRequiredService<IWorkflowEventStore>());
        var stream = batch.StreamId.InstanceId.Value;
        var rows = batch.OutboxRecords.ToArray();
        var now = Start;
        EventStoreCertificationTests.SetClaimClock(store, () => now);
        var grouped = Request(root) with { ClaimedAt = Start.AddDays(1) };
        var ordinary = grouped with { Grouping = null, MaxCount = 1 };
        var prior = await authority.UpdateAuthorityAsync(stream, (row, _) => row.Current, token);
        Assert.Equal(partial, prior is not null);
        var expected = new Dictionary<OutboxRecordId, int>();
        foreach (var row in rows.Take(3))
        {
            var state = (await store.GetStateAsync(row.OutboxRecordId, token)).Value;
            if (state == OutboxRecordState.Dispatched) continue;
            Assert.Equal(OutboxRecordState.Claimed, state);
            expected.Add(row.OutboxRecordId, 2);
        }
        Assert.Equal(partial ? 2 : 3, expected.Count);
        var untouched = rows[3].OutboxRecordId;
        Assert.Equal(OutboxRecordState.Pending, (await store.GetStateAsync(untouched, token)).Value);
        now = Start + Lease - TimeSpan.FromMilliseconds(1);
        Assert.Empty(await store.ClaimAsync(ordinary, token));
        Assert.Empty(await store.ClaimAsync(grouped, token));

        // A compatible ordinary reader can take the still-pending fourth member
        // only when the final live sibling expires. It blocks the grouped reader.
        now = Start + Lease;
        var fresh = Assert.Single(await store.ClaimAsync(ordinary, token));
        Assert.Equal(untouched, fresh.OutboxRecordId);
        Assert.Equal(1, fresh.DispatchAttempt);
        Assert.Empty(await store.ClaimAsync(grouped, token));
        Assert.True(await store.MarkAsync(untouched, 1, OutboxRecordState.Dispatched, token));
        var replacements = await store.ClaimAsync(grouped, token);
        Assert.Equal(expected.Count, replacements.Count);
        Assert.Empty(await store.ClaimAsync(ordinary, token));
        var current = Assert.IsType<ExecutionGrant>(await authority.UpdateAuthorityAsync(stream,
            (row, time) => row.Take(Guid.NewGuid(), "billing", time, InstanceControl.None, driving: true), token));
        if (prior is not null)
        {
            Assert.True(current.Epoch > prior.Epoch);
            Assert.False(await authority.UpdateAuthorityAsync(stream, (row, time) => row.Release(prior, time, false), token));
        }
        foreach (var claim in replacements)
        {
            Assert.Equal(stream, claim.ClaimedStreamId);
            var id = claim.OutboxRecordId;
            Assert.True(expected.Remove(id, out var attempt));
            Assert.Equal(attempt, claim.DispatchAttempt);
            Assert.False(await store.MarkAsync(id, 1, OutboxRecordState.Dispatched, token));
            Assert.False(await store.MarkPoisonedAsync(id, 1, "stale", null, token));
            Assert.False(await store.ReleaseAsync(id, 1, token));
            Assert.True(await store.MarkAsync(id, attempt, OutboxRecordState.Dispatched, token));
        }
        Assert.Empty(expected);
        Assert.True(await authority.UpdateAuthorityAsync(stream, (row, time) => row.Release(current, time, false), token));
        foreach (var row in rows)
            Assert.Equal(OutboxRecordState.Dispatched, (await store.GetStateAsync(row.OutboxRecordId, token)).Value);
        Assert.Empty(await store.ClaimAsync(grouped, token));
    }
}

[Trait("AC", "AC-685")]
public sealed class InMemoryGroupedRecoveryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task AbandonedGroupInOneStore(bool partial) =>
        GroupedRecoveryCertification.SameStoreAsync(partial, TestContext.Current.CancellationToken);
}
