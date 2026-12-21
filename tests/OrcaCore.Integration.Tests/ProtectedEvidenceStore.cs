using Npgsql;
using Microsoft.Extensions.DependencyInjection;
using OrcaCore.Hosting.ResourceLeases;

namespace OrcaCore.Integration.Tests;

// Controlled integration boundary. The authoritative observation is written in a separate
// transaction only after the integration has refused the request or rolled all its work back.
internal sealed class ProtectedEvidenceStore(NpgsqlDataSource data) : IProtectedEffectReader
{
    public ProtectedEffectIssuer Issuer { get; } = new("integration.postings", 1, "postgresql-controlled-ledger-v1");

    internal void Register<T>(IServiceCollection services) => services
        .AddSingleton(new ProtectedEffectPolicy(typeof(T), Issuer))
        .AddSingleton<IProtectedEffectReader>(this);

    public async ValueTask<ProtectedEffectEvidence?> ReadAsync(ProtectedEffectQuery query, CancellationToken token)
    {
        if (!query.Failed || query.Submission is not null) return null;
        await using var lookup = data.CreateCommand(
            "select verdict, receipt from protected_dispositions where correlation=$1");
        lookup.Parameters.AddWithValue(query.Correlation);
        await using var reader = await lookup.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token)) return null;
        var verdict = reader.GetString(0) switch
        {
            "Rejected" => ProtectedEffectVerdict.Rejected,
            "RolledBack" => ProtectedEffectVerdict.RolledBack,
            _ => throw new InvalidDataException("Unknown disposition.")
        };
        var receipt = reader.GetGuid(1);
        return new(Issuer, query.Correlation, query.OccurrenceDigest, verdict,
            receipt.ToString("N"), $"protected_dispositions/{receipt:N}");
    }

    internal async Task InitializeAsync(CancellationToken token)
    {
        await using var setup = data.CreateCommand("""
            create table protected_dispositions (
                correlation uuid primary key, verdict text not null,
                receipt uuid not null unique default gen_random_uuid()
            );
            create table protected_independent_sends (operation text primary key);
            """);
        await setup.ExecuteNonQueryAsync(token);
    }

    internal async Task RecordAsync(string verdict, CancellationToken token)
    {
        await using var record = data.CreateCommand(
            "insert into protected_dispositions(correlation, verdict) values ($1, $2)");
        record.Parameters.AddWithValue(ProtectedEffectQuery.CurrentCorrelation);
        record.Parameters.AddWithValue(verdict);
        Assert.Equal(1, await record.ExecuteNonQueryAsync(token));
    }

    internal async Task SendAsync(string operation, CancellationToken token)
    {
        await using var send = data.CreateCommand("insert into protected_independent_sends values ($1)");
        send.Parameters.AddWithValue(operation);
        Assert.Equal(1, await send.ExecuteNonQueryAsync(token));
    }

    internal async Task<(int Receipts, int Sends)> CountsAsync(CancellationToken token)
    {
        await using var counts = data.CreateCommand("""
            select (select count(*)::int from protected_dispositions),
                   (select count(*)::int from protected_independent_sends)
            """);
        await using var reader = await counts.ExecuteReaderAsync(token);
        Assert.True(await reader.ReadAsync(token));
        return (reader.GetInt32(0), reader.GetInt32(1));
    }
}
