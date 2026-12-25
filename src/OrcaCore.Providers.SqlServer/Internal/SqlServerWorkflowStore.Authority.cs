using OrcaCore.Abstractions.Providers;
using Microsoft.Data.SqlClient;

namespace OrcaCore.Providers.SqlServer.Internal;

internal sealed partial class SqlServerWorkflowStore : IOrdinaryAdmissionStore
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
        catch (Exception error) when (token.IsCancellationRequested && IsCancellation(error))
        {
            throw new OperationCanceledException("SQL Server recovery discovery was cancelled.", error, token);
        }
    }

    // SqlClient does not always report a cancelled command as a cancelled task. It can throw
    // InvalidOperationException while sending the command, or SqlException with its own error 0.
    // SQL Server adds error 3980 when the attention signal reaches it before the batch starts.
    private static bool IsCancellation(Exception error) =>
        (error is SqlException or InvalidOperationException) &&
        error.Message.Contains("Operation cancelled by user", StringComparison.OrdinalIgnoreCase) &&
        (error is not SqlException native || native.Errors.Cast<SqlError>().All(item => item.Number is 0 or 3980));
}
