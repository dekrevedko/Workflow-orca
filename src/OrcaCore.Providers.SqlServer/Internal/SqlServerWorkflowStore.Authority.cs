using OrcaCore.Abstractions.Providers;
using Microsoft.Data.SqlClient;

namespace OrcaCore.Providers.SqlServer.Internal;

internal sealed partial class SqlServerWorkflowStore : IInstanceAuthorityStore
{
    // All ports on this host stay bound to the first observed store,
    // even when governance has only performed reads before a restore.
    internal WorkflowCatalogIncarnation IncarnationGuard => documents.Incarnation;
    private RelationalInstanceAuthority Authority => new(
        async token =>
        {
            await documents.InitializeAsync(token).ConfigureAwait(false);
            var connection = new SqlConnection(documents.ConnectionString);
            try
            {
                await connection.OpenAsync(token).ConfigureAwait(false);
                return connection;
            }
            catch
            {
                await connection.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }, SqlServerSchema.QuoteSchema(documents.Schema) + ".", false, InstanceAuthorityClock, IncarnationGuard);

    public ValueTask<DateTimeOffset> UtcNowAsync(CancellationToken token) => Authority.UtcNowAsync(token);

    public ValueTask<T> UpdateAuthorityAsync<T>(Guid instance, Func<InstanceAuthority, DateTimeOffset, T> apply,
        CancellationToken token) => Authority.UpdateAsync(instance, apply, token);

    public async ValueTask<IReadOnlyList<Guid>> DiscoverExpiredAsync(int limit, CancellationToken token, Guid? after = null)
    {
        try
        {
            return await Authority.DiscoverAsync(limit, token, after).ConfigureAwait(false);
        }
        // Stopping recovery can interrupt the shared admission lock. SqlClient sometimes
        // reports the attention acknowledgement as a native error on this read-only scan.
        catch (SqlException error) when (token.IsCancellationRequested &&
            error.Message.Contains("Operation cancelled by user", StringComparison.OrdinalIgnoreCase) &&
            error.Errors.Cast<SqlError>().All(item => item.Number == 0))
        {
            throw new OperationCanceledException("SQL Server recovery discovery was cancelled.", error, token);
        }
    }
}
