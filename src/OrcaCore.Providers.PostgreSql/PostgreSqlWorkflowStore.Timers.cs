using Npgsql;
using NpgsqlTypes;
using OrcaCore.Abstractions.Durable;
using OrcaCore.Abstractions.Ids;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Providers.PostgreSql;

internal sealed class PostgreSqlTimerScheduler(NpgsqlDataSource dataSource, InstanceAuthorityClock clock)
{
    internal async Task<IReadOnlyList<TimerClaim>> ClaimTimersAsync(
        int maxCount, TimeSpan leaseDuration, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxCount);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(leaseDuration, TimeSpan.Zero);
        await using var connection = await dataSource.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(
            """
            with locked as materialized (
                select timer_id, fire_at, claimed_until
                from orcacore_timers
                where fire_at <= coalesce(@test_now, statement_timestamp())
                  and (claimed_until is null or claimed_until <= coalesce(@test_now, statement_timestamp()))
                order by fire_at, timer_id
                for update skip locked
                limit @max_count
            ), sampled as materialized (
                select *, coalesce(@test_now, clock_timestamp()) as sampled_at from locked
            )
            update orcacore_timers t set claimed = true, claim_attempt = gen_random_uuid(),
                claimed_until = s.sampled_at + @duration
            from sampled s
            where t.timer_id = s.timer_id and s.fire_at <= s.sampled_at
              and (s.claimed_until is null or s.claimed_until <= s.sampled_at)
            returning t.timer_id, t.instance_id, t.command_id, s.sampled_at, t.claim_attempt;
            """, connection);
        command.Parameters.Add("test_now", NpgsqlDbType.TimestampTz).Value = (object?)clock.TestUtcNow?.Invoke() ?? DBNull.Value;
        command.Parameters.AddWithValue("max_count", maxCount);
        command.Parameters.AddWithValue("duration", leaseDuration);
        var claims = new List<TimerClaim>();
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            claims.Add(new TimerClaim(new FireTimerCommand
            {
                TimerId = new TimerId(reader.GetGuid(0)),
                InstanceId = InstanceId.Parse(reader.GetGuid(1).ToString()),
                CommandId = new CommandId(reader.GetGuid(2)),
                RequestedAt = reader.GetFieldValue<DateTimeOffset>(3)
            }, reader.GetGuid(4)));
        }
        return claims;
    }

    internal async Task<bool> SettleTimerAsync(TimerClaim claim, bool complete, CancellationToken token)
    {
        await using var connection = await dataSource.OpenConnectionAsync(token).ConfigureAwait(false);
        // Only the matching attempt can lock this row. A failed expiry check
        // retires the attempt permanently without deleting the pending timer.
        await using var command = new NpgsqlCommand(
            """
            with locked as materialized (
                select timer_id, claimed_until from orcacore_timers
                where timer_id = @timer_id and instance_id = @instance_id and command_id = @command_id
                  and claimed and claim_attempt = @attempt
                for update
            ), decision as materialized (
                select timer_id, coalesce(claimed_until > coalesce(@test_now, clock_timestamp()), false) as live from locked
            ), completed as (
                delete from orcacore_timers t using decision d
                where t.timer_id = d.timer_id and @complete and d.live
                returning true as applied
            ), released as (
                update orcacore_timers t set claimed = false, claimed_until = null, claim_attempt = null
                from decision d where t.timer_id = d.timer_id and not (@complete and d.live)
                returning d.live as applied
            )
            select applied from completed union all select applied from released;
            """, connection);
        command.Parameters.Add("test_now", NpgsqlDbType.TimestampTz).Value = (object?)clock.TestUtcNow?.Invoke() ?? DBNull.Value;
        command.Parameters.AddWithValue("timer_id", claim.Command.TimerId.Value);
        command.Parameters.AddWithValue("instance_id", claim.Command.InstanceId.Value);
        command.Parameters.AddWithValue("command_id", claim.Command.CommandId.Value);
        command.Parameters.AddWithValue("attempt", claim.Attempt);
        command.Parameters.AddWithValue("complete", complete);
        return await command.ExecuteScalarAsync(token).ConfigureAwait(false) is true;
    }

    internal static async Task<bool> TryUpsertTimerSchedulesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        ProviderCommitBatch batch,
        CancellationToken cancellationToken)
    {
        foreach (var request in batch.TimerSchedules.OrderBy(timer => timer.TimerId.Value))
        {
            if (!batch.StreamId.InstanceId.Equals(request.InstanceId) ||
                !await TryUpsertTimerScheduleAsync(connection, transaction, request, cancellationToken).ConfigureAwait(false))
                return false;
        }
        return true;
    }

    private static async Task<bool> TryUpsertTimerScheduleAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        TimerScheduleRequest request,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            insert into orcacore_timers (
                timer_id,
                instance_id,
                command_id,
                fire_at,
                wakeup_name,
                claimed,
                claimed_until)
            values (
                @timer_id,
                @instance_id,
                @command_id,
                @fire_at,
                @wakeup_name,
                false,
                null)
            on conflict (timer_id) do update set
                command_id = excluded.command_id,
                fire_at = excluded.fire_at,
                wakeup_name = excluded.wakeup_name,
                claimed = false,
                claim_attempt = null,
                claimed_until = null
            where orcacore_timers.instance_id = excluded.instance_id;
            """,
            connection,
            transaction);
        command.Parameters.AddWithValue("timer_id", request.TimerId.Value);
        command.Parameters.AddWithValue("instance_id", request.InstanceId.Value);
        command.Parameters.AddWithValue("command_id", request.CommandId.Value);
        command.Parameters.AddWithValue("fire_at", request.FireAt);
        command.Parameters.AddWithValue("wakeup_name", request.WakeupName);

        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) == 1;
    }
}
