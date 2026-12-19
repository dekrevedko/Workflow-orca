using Npgsql;
using OrcaCore.Abstractions.Ids;

namespace OrcaCore.Providers.PostgreSql;

// A single private, non-pooled session holds all this worker's execution locks.
// No transaction or workflow lane is held across application code. PostgreSQL
// drops the locks when the session dies, including on worker loss.
internal sealed class PostgreSqlStepActivity(string connectionString) : IAsyncDisposable
{
    private const string Key = "hashtextextended(current_schema() || ':orcacore-step:' || @id::text, 1)";
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<Guid, Registration> active = [];
    private readonly CancellationTokenSource stopping = new();
    private NpgsqlConnection? session;
    private Task? monitor;
    private bool disposed;

    internal async ValueTask<IAsyncDisposable?> TryEnterAsync(
        InstanceId instance, Action<Exception?> signal, CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            // PostgreSQL session locks are reentrant on the same connection.
            if (active.ContainsKey(instance.Value)) return null;
            if (!await TryAcquireAsync(instance.Value, token).ConfigureAwait(false)) return null;
            var registration = new Registration(this, instance.Value, signal);
            active.Add(instance.Value, registration);
            monitor ??= MonitorAsync(stopping.Token);
            return registration;
        }
        catch (Exception error)
        {
            await RetireAsync(error).ConfigureAwait(false);
            throw;
        }
        finally { gate.Release(); }
    }

    private async ValueTask<bool> TryAcquireAsync(Guid id, CancellationToken token)
    {
        if (session is not null)
        {
            try { return await TryLockAsync(session, id).ConfigureAwait(false); }
            catch (NpgsqlException error) when (error.IsTransient && active.Count == 0 && !token.IsCancellationRequested)
            {
                // A backend can disappear between steps. Retire it before the
                // single fresh attempt. Never replace a live owner's session.
                await RetireAsync(error).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
            }
        }

        var options = new NpgsqlConnectionStringBuilder(connectionString)
        {
            Multiplexing = false, Pooling = false, Enlist = false
        };
        session = new NpgsqlConnection(options.ConnectionString);
        await session.OpenAsync(token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        return await TryLockAsync(session, id).ConfigureAwait(false);
    }

    private static async ValueTask<bool> TryLockAsync(NpgsqlConnection connection, Guid id)
    {
        // Do not cancel a sent lock command. A lost acknowledgement must
        // retire the session before any of its locks can be used again.
        await using var cmd = new NpgsqlCommand($"select pg_try_advisory_lock({Key})", connection);
        cmd.Parameters.AddWithValue("id", id);
        return await cmd.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false) is true;
    }

    private async Task MonitorAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
        {
            await gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (active.Count == 0) continue;
                await using var cmd = new NpgsqlCommand("""
                    select instance_id from orcacore_instance_projections
                    where instance_id = any(@ids)
                      and status in ('CancellationRequested', 'Cancelled', 'Terminated', 'TimedOut')
                    """, session);
                cmd.Parameters.AddWithValue("ids", active.Keys.ToArray());
                await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                    active[reader.GetGuid(0)].Signal(null);
            }
            catch (Exception error)
            {
                await RetireAsync(error).ConfigureAwait(false);
            }
            finally { gate.Release(); }
        }
    }

    private async ValueTask ExitAsync(Registration registration)
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!active.TryGetValue(registration.Id, out var current) || current != registration) return;
            await using var cmd = new NpgsqlCommand($"select pg_advisory_unlock({Key})", session);
            cmd.Parameters.AddWithValue("id", registration.Id);
            if (await cmd.ExecuteScalarAsync(CancellationToken.None).ConfigureAwait(false) is not true)
                throw new InvalidOperationException("The PostgreSQL execution lock was lost.");
            active.Remove(registration.Id);
        }
        catch (Exception error)
        {
            await RetireAsync(error).ConfigureAwait(false);
            throw;
        }
        finally { gate.Release(); }
    }

    private async ValueTask RetireAsync(Exception error)
    {
        foreach (var entry in active.Values) entry.Signal(error);
        active.Clear();
        var previous = session;
        session = null;
        if (previous is not null) await previous.DisposeAsync().ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed) return;
            disposed = true;
            stopping.Cancel();
            await RetireAsync(new ObjectDisposedException(nameof(PostgreSqlStepActivity))).ConfigureAwait(false);
        }
        finally { gate.Release(); }
        try { if (monitor is not null) await monitor.ConfigureAwait(false); }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        stopping.Dispose();
    }

    private sealed class Registration(PostgreSqlStepActivity owner, Guid id, Action<Exception?> signal) : IAsyncDisposable
    {
        internal Guid Id => id;
        internal void Signal(Exception? error) => signal(error);
        public ValueTask DisposeAsync() => owner.ExitAsync(this);
    }
}
