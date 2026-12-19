using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Providers.PostgreSql;

internal sealed partial class PostgreSqlWorkflowStore : IInstanceAuthorityStore
{
    private RelationalInstanceAuthority Authority => new(
        async token => await dataSource.OpenConnectionAsync(token).ConfigureAwait(false),
        "", true, InstanceAuthorityClock);

    public ValueTask<DateTimeOffset> UtcNowAsync(CancellationToken token) => Authority.UtcNowAsync(token);

    public ValueTask<T> UpdateAuthorityAsync<T>(Guid instance, Func<InstanceAuthority, DateTimeOffset, T> apply,
        CancellationToken token) => Authority.UpdateAsync(instance, apply, token);

    public ValueTask<IReadOnlyList<Guid>> DiscoverExpiredAsync(int limit, CancellationToken token, Guid? after = null) =>
        Authority.DiscoverAsync(limit, token, after);
}
