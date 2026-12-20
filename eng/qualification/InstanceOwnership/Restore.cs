using System.Diagnostics;
using System.Security.Cryptography;
using Npgsql;
using OrcaCore;
using OrcaCore.Hosting;
using OrcaCore.Hosting.ResourceLeases;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

internal static partial class Program
{
    // Every database, role and schema belongs to this invocation's disposable container.
    // Never accept a caller-supplied server or use the production database.
    static async Task Restore(PostgreSqlContainer db)
    {
        var server = db.GetConnectionString();
        var secrets = new[] { "worker", "restore_role", "successor" }.ToDictionary(
            user => user, _ => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)));
        string Connection(string user, string database) => new NpgsqlConnectionStringBuilder(server)
        {
            Username = user, Password = secrets[user], Database = database, Pooling = false
        }.ConnectionString;
        async Task<object?> Sql(string connection, string text)
        {
            await using var client = new NpgsqlConnection(connection);
            await client.OpenAsync(Ct);
            await using var cmd = new NpgsqlCommand(text, client);
            return await cmd.ExecuteScalarAsync(Ct);
        }
        async Task Denied(string connection)
        {
            try { await Sql(connection, "select 1"); }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.InsufficientPrivilege) { return; }
            throw new InvalidOperationException("Excluded deployment retained database access.");
        }
        async Task Utility(params string[] args)
        {
            var process = await db.ExecAsync(args, Ct);
            Check(process.ExitCode == 0, "Database utility failed: " + process.Stderr);
        }
        var old = Connection("worker", "postgres");
        var recovery = Connection("restore_role", "recovery");
        var next = Connection("successor", "recovery");
        var recoveryAdmin = new NpgsqlConnectionStringBuilder(server) { Database = "recovery" }.ConnectionString;
        const string Identity = "select incarnation from drill.orcacore_execution_store where protocol=2";
        await Sql(server, $"""
            revoke all on database postgres from public;
            create role worker login password '{secrets["worker"]}';
            create role restore_role login password '{secrets["restore_role"]}';
            create role successor login password '{secrets["successor"]}';
            grant connect on database postgres to worker;
            create schema drill authorization worker;
            """);
        await Sql(server, "create database recovery owner restore_role");
        await Sql(server, "revoke all on database recovery from public");
        await Denied(Connection("worker", "recovery"));
        await Denied(next);

        InstanceId original;
        InstanceId completed;
        Guid before;
        using (var app = HostFor(old, "drill"))
        {
            await app.StartAsync(Ct);
            var ready = Catalog(app).GetRequiredHandle(Idle.Reference);
            var wait = (await ready.StartOrGetAsync(42, Key("preserved"), Ct)).GetHandleOrThrow();
            await Until(async () => (await wait.GetSnapshotAsync(Ct)).ActiveWaits.Count == 1);
            original = wait.InstanceId;
            var active = Catalog(app).GetRequiredHandle(Work.Reference);
            var pending = active.StartOrGetAsync(7, Key("drain"), Ct).AsTask();
            await Get(7).Entry.Task.WaitAsync(Ct);
            // Close input at the caller, finish the one outstanding body and then drain the pumps.
            var time = Stopwatch.GetTimestamp();
            Get(7).Release.SetResult();
            var finished = (await pending).GetHandleOrThrow();
            Check(await finished.WaitForOutputAsync(Ct) == 7 && Get(7).Entries == 1, "Body failed to drain");
            completed = finished.InstanceId;
            var pools = app.Services.GetRequiredService<IDurableResourcePoolManagement>();
            var state = await pools.GetAsync(Pool, Ct);
            Check(state.ReservedUnits == 0 && state.QueuedRequestCount == 0, "Outstanding reservations");
            await app.StopAsync(Ct);
            Record("drained", new { elapsedMs = Elapsed(time), activeBodies = 0, completed = 1, waiting = 1 });
        }
        before = (Guid)(await Sql(server, Identity))!;
        const string NoGrants = "select count(*) from drill.orcacore_instance_authority where payload::jsonb->>'Current' is not null";
        Check((long)(await Sql(server, NoGrants))! == 0, "Live ownership after drain");
        await Sql(server, "revoke connect on database postgres from worker");
        await Denied(old);
        Check((long)(await Sql(server, "select count(*) from pg_stat_activity where usename='worker'"))! == 0, "Live old session");

        // Exercise the pre-admission rollback path while the destination is still excluded.
        await Sql(server, "grant connect on database postgres to worker");
        Check((Guid)(await Sql(old, Identity))! == before, "Source generation changed on rollback");
        await Denied(next);
        using (var rollback = HostFor(old, "drill"))
        {
            await rollback.StartAsync(Ct);
            var previous = await Catalog(rollback).GetRequiredHandle(Work.Reference).GetInstanceAsync(completed, Ct);
            var preserved = await Catalog(rollback).GetRequiredHandle(Idle.Reference).GetInstanceAsync(original, Ct);
            Check(await previous.WaitForOutputAsync(Ct) == 7 && Get(7).Entries == 1 &&
                (await preserved.GetSnapshotAsync(Ct)).ActiveWaits.Count == 1, "Invalid pre-admission rollback");
            await rollback.StopAsync(Ct);
        }
        await Sql(server, "revoke connect on database postgres from worker");
        await Denied(old);
        Check((long)(await Sql(server, "select count(*) from pg_stat_activity where usename='worker'"))! == 0
            && (long)(await Sql(server, NoGrants))! == 0, "Rollback did not drain");
        Record("excluded", new { oldSessions = 0, rollbackBeforeAdmission = true });
        await Utility("pg_dump", "-U", "postgres", "-d", "postgres", "-n", "drill", "-Fc", "-f", "/tmp/ownership.dump");
        await Utility("pg_restore", "-U", "restore_role", "-d", "recovery", "--no-owner", "--no-privileges",
            "--single-transaction", "/tmp/ownership.dump");
        Check((Guid)(await Sql(recovery, Identity))! == before, "Unexpected backup identity");
        NpgsqlConnection.ClearAllPools();
        var rotation = await File.ReadAllTextAsync("RotateRestoredAuthority.sql", Ct);
        await Sql(recovery, rotation);
        var after = (Guid)(await Sql(recovery, Identity))!;
        Check(before != after && (long)(await Sql(recovery, NoGrants))! == 0, "Failed to rotate");
        await Denied(old);
        await Denied(next);
        // Admit exactly one fresh cohort. No source writer gains access to the restored database.
        await Sql(recoveryAdmin, "grant connect on database recovery to successor; grant restore_role to successor");
        using var replacement = HostFor(next, "drill");
        await replacement.StartAsync(Ct);
        var rebound = (await Catalog(replacement).GetRequiredHandle(Work.Reference)
            .StartOrGetAsync(7, Key("drain"), Ct)).GetHandleOrThrow();
        Check(rebound.InstanceId.Equals(completed) && await rebound.WaitForOutputAsync(Ct) == 7 && Get(7).Entries == 1,
            "Completed work executed twice");
        var parked = (await Catalog(replacement).GetRequiredHandle(Idle.Reference)
            .StartOrGetAsync(42, Key("preserved"), Ct)).GetHandleOrThrow();
        Check(parked.InstanceId.Equals(original), "Start binding lost");
        await Wake(replacement, parked, 42);
        var fresh = (await Catalog(replacement).GetRequiredHandle(Fast.Reference)
            .StartOrGetAsync(9, Key("fresh"), Ct)).GetHandleOrThrow();
        Check(await fresh.WaitForOutputAsync(Ct) == 9, "New admission did not finish");
        await replacement.StopAsync(Ct);
        await Denied(old);
        await Denied(Connection("worker", "recovery"));
        await Denied(Connection("successor", "postgres"));
        Check((Guid)(await Sql(server, Identity))! == before && (Guid)(await Sql(recovery, Identity))! == after,
            "Cohorts crossed store identities");
        Record("restored", new { before, after, oldWriterExcluded = true, completedReplay = true,
            resumed = 1, freshAdmission = 1, physicalEntries = Get(7).Entries });
    }
}
