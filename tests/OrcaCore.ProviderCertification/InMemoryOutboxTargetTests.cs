using System.Collections;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.InMemory;
using OrcaCore.TestSupport.Providers;
using Xunit;

namespace OrcaCore.ProviderCertification;

public sealed class InMemoryOutboxTargetStore : OutboxTargetStore
{
    private object? backing;

    // The first host owns the data. Later hosts are reconstructed over that surviving store.
    protected override IServiceCollection Services()
    {
        var services = new ServiceCollection().AddOrcaCoreInMemoryDurableProvider();
        return backing is null ? services : services.AddSingleton(backing.GetType(), backing);
    }

    public override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        backing = Host.GetRequiredService<IWorkflowEventStore>();
    }

    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    // The provider compiles its own copy of the row type, so read its properties by name.
    private IEnumerable<string> Rows(Guid? except = null)
    {
        var provider = Host.GetRequiredService<IWorkflowOutboxStore>();
        var rows = (IDictionary)provider.GetType().GetField("outbox", Fields)!.GetValue(provider)!;
        return rows.Keys.Cast<OutboxRecordId>().Where(key => key.Value != except).Select(key => rows[key]!)
            .Select(row => string.Join('|', row.GetType().GetProperties().OrderBy(p => p.Name, StringComparer.Ordinal)
                .Select(p => p.Name + "=" + JsonSerializer.Serialize(p.GetValue(row), p.PropertyType)))).Order(StringComparer.Ordinal);
    }

    public override Task<string> OtherRowsAsync(Guid outboxRecordId, CancellationToken token) =>
        Task.FromResult(string.Join('\n', Rows(outboxRecordId)));

    public override Task<string> EvidenceAsync(CancellationToken token)
    {
        var provider = Host.GetRequiredService<IWorkflowOutboxStore>();
        var ledger = provider.GetType().GetField("recovery", Fields)!.GetValue(provider)!;
        var history = ledger.GetType().GetFields(Fields).Where(f => typeof(IEnumerable).IsAssignableFrom(f.FieldType))
            .Select(f => f.Name + "=" + string.Join('\n', ((IEnumerable)f.GetValue(ledger)!).Cast<object>().Select(o => JsonSerializer.Serialize(o, o.GetType()))));
        return Task.FromResult(string.Join('\n', Rows().Concat(history)));
    }
}

public sealed class InMemoryOutboxTargetTests(InMemoryOutboxTargetStore store)
    : OutboxTargetCertification(store), IClassFixture<InMemoryOutboxTargetStore>;

/// <summary>The reusable store backs engine tests, so it must refuse the same requests as the providers.</summary>
public sealed class TestStoreOutboxTargetTests
{
    [Theory]
    [Trait("AC", "AC-712")]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    [InlineData(5, false)]
    [InlineData(999, false)]
    [InlineData(-1, false)]
    public async Task TargetIsLimitedToDispatchOutcomes(int target, bool accepted)
    {
        var token = TestContext.Current.CancellationToken;
        var store = new FakeWorkflowEventStore();
        var row = new OutboxWrite(OutboxRecordId.New(), "invoice-notice", [7]);
        Assert.True((await store.AppendAsync(new ProviderCommitBatch
        {
            StreamId = new(InstanceId.Parse(Guid.NewGuid().ToString())), ExpectedVersion = StreamVersion.Empty,
            OutboxRecords = [row]
        }, token)).IsSuccess);
        var claim = Assert.Single(await store.ClaimAsync(1, token));
        Assert.Equal(accepted, await store.MarkAsync(claim.OutboxRecordId, claim.DispatchAttempt, (OutboxRecordState)target, token));
        Assert.Equal(accepted ? target : 2, (int)(await store.GetStateAsync(claim.OutboxRecordId, token)).Value);
        Assert.Equal(!accepted, await store.MarkAsync(claim.OutboxRecordId, claim.DispatchAttempt, OutboxRecordState.Dispatched, token));
    }
}
