using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Providers.SqlServer.Internal;

internal sealed partial class SqlServerWorkflowStore : IDeadLetterBackend, IExternalDispatchGuard
{
    public Task<bool> BeginSendAsync(OutboxWrite claim, string? destination, CancellationToken token) =>
        ExecuteClaimAsync(engine => engine.BeginSendAsync(claim, destination, token), token, work: claim.OutboxRecordId.Value);

    public async Task<RecoveryResponse> ExecuteRecoveryAsync(RecoveryRequest request, CancellationToken token)
    {
        // Discover only a lock key. The episode, scope, command and original delivery are all
        // re-read under exclusion, after taking the same authority lock as a normal append.
        var target = request is { IsCommand: true, Authorized: true, EpisodeId: { } id }
            ? await ObserveAsync(engine => Task.FromResult(engine.RecoveryTarget(id)), token, "episode", id.ToString("D")).ConfigureAwait(false)
            : null;
        return await WithRecoveryAsync(target,
            (engine, store) => Task.FromResult(engine.ExecuteRecovery(request, store)), token,
            (records, ct) => records.LoadRecoveryAsync(request, target, ct)).ConfigureAwait(false);
    }

    private Task ExecuteInboxFailureAsync(InboxRecordIdentity identity, Func<SqlServerWorkflowStateEngine, Task> operation, CancellationToken token) =>
        WithRecoveryAsync(InboxFailureScope.Current?.Target, async (engine, _) =>
        {
            await operation(engine).ConfigureAwait(false);
            return true;
        }, token, (records, ct) => records.LoadInboxFailureAsync(identity, InboxFailureScope.Current?.Target, ct));

    private Task<T> WithRecoveryAsync<T>(Guid? target, Func<SqlServerWorkflowStateEngine, Guid, Task<T>> operation,
        CancellationToken token, Func<SqlServerWorkflowRecords, CancellationToken, Task> load)
    {
        InstanceAuthority? authority = null;
        Guid store = default;
        Func<Task<DateTimeOffset>> readClock = null!;
        return ChangeAsync(
            async engine =>
            {
                engine.RecoveryAuthority = authority;
                engine.ClaimTime = await readClock().ConfigureAwait(false);
                return await operation(engine, store).ConfigureAwait(false);
            }, token, load: load, validate: async (connection, transaction) =>
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = $"select incarnation from {SqlServerSchema.QuoteSchema(documents.Schema)}." +
                    "[orcacore_execution_store] where protocol=2";
                store = await command.ExecuteScalarAsync(token).ConfigureAwait(false) is Guid current
                    ? current : throw new InvalidOperationException("Missing workflow store incarnation.");
                readClock = async () => await Authority.TimeAsync(connection, transaction, token).ConfigureAwait(false);
            }, beforeLock: async (connection, transaction) =>
            {
                if (target is { } instance)
                    (authority, _) = await Authority.LockAsync(connection, transaction, instance, token).ConfigureAwait(false);
            }, beforeCommit: async (connection, transaction, _) =>
            {
                if (authority is not null)
                    await Authority.SaveAsync(connection, transaction, authority, token).ConfigureAwait(false);
            });
    }
}
