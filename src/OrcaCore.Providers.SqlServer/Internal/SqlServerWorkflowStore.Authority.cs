using System.Globalization;
using System.Resources;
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

    public ValueTask<IReadOnlyList<Guid>> DiscoverExpiredAsync(int limit, CancellationToken token, Guid? after = null) =>
        AwaitRecoveryAsync(Authority.DiscoverAsync(limit, token, after), token);

    private static async ValueTask<IReadOnlyList<Guid>> AwaitRecoveryAsync(
        ValueTask<IReadOnlyList<Guid>> scan, CancellationToken token)
    {
        try
        {
            return await scan.ConfigureAwait(false);
        }
        catch (Exception error) when (token.IsCancellationRequested && IsCancellation(error))
        {
            throw new OperationCanceledException("SQL Server recovery discovery was cancelled.", error, token);
        }
    }

    // SqlClient can report attention as InvalidOperationException while sending or as
    // SqlException with error 0, sometimes alongside server error 3980. Error 0 alone
    // is ambiguous, so require the driver's own localized cancellation acknowledgement.
    private static readonly ResourceManager ClientMessages =
        new("Microsoft.Data.SqlClient.Resources.Strings", typeof(SqlException).Assembly);

    internal static bool IsCancellation(Exception error)
    {
        if (error is not (SqlException or InvalidOperationException) ||
            error is SqlException native && native.Errors.Cast<SqlError>().Any(item => item.Number is not (0 or 3980)))
            return false;

        // A completion on a driver thread can use the neutral culture.
        bool Matches(CultureInfo culture) =>
            ClientMessages.GetString("SQL_OperationCancelled", culture) is { Length: > 0 } marker &&
            error.Message.Contains(marker, StringComparison.Ordinal);

        return Matches(CultureInfo.CurrentUICulture) || Matches(CultureInfo.InvariantCulture);
    }
}
