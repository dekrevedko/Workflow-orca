using System.Diagnostics;
using System.Text.Json;
using static Evidence;

internal sealed class Rehearsal(string previewApp, string candidateApp, CancellationToken token)
{
    private readonly string admin = Env("ORCA_P06_ADMIN");
    private readonly string container = Env("ORCA_P06_CONTAINER");

    private sealed record Store(string Database, string Schema, string Role, string App)
    {
        internal string Password { get; } = Guid.NewGuid().ToString("N");
    }

    private Store Preview => preview ??= new("p06_old", "p06_preview", "p06_preview_writer", previewApp);
    private Store Candidate => candidate ??= new("p06_new", "p06_candidate", "p06_candidate_writer", candidateApp);
    private Store Restored => restored ??= new("p06_restore", "p06_candidate", "p06_restore_writer", candidateApp);
    private Store? preview, candidate, restored;

    internal async Task RunAsync()
    {
        VerifyLoadedPackages();
        var version = await Native.ScalarAsync<string>(admin, "show server_version", token);
        Require(version.StartsWith("17.", StringComparison.Ordinal), "P06 requires PostgreSQL major version 17.");
        Require(await Native.ScalarAsync<string>(admin, "show max_prepared_transactions", token) == "0",
            "P06 fixture disables prepared transactions.");
        Write("postgresql", new { version });

        await PrepareAsync(Preview, createSchema: true);
        await PrepareAsync(Candidate, createSchema: false);
        await InvokeAsync(Preview, ["connect", "allowed"]);
        await InvokeAsync(Candidate, ["connect", "allowed"]);
        await InvokeAsync(Preview, ["connect", "42501"], Candidate.Database);
        await InvokeAsync(Candidate, ["connect", "42501"], Preview.Database);
        await Native.ExecuteAsync(Owner(Preview), "create table p06_preview.p06_fence_marker (value int primary key)", token);

        var old = Receipt(await InvokeAsync(Preview, ["admit"]), "admitted");
        var oldFrame = await FrameAsync(Preview, "preview-drained");
        await using (var held = Launch(Preview, ["hold"]))
        {
            var witness = await held.ExpectAsync("writer-held", token);
            var pid = witness.GetProperty("ProcessID").GetInt32();
            await SetLoginAsync(Preview, false);
            await InvokeAsync(Preview, ["connect", "28000"]);
            await held.SendAsync("probe");
            await held.ExpectAsync("writer-still-live", token);
            var sessions = await SessionsAsync(Preview);
            Require(sessions == 1 && await Native.ScalarAsync<bool>(admin,
                $"select exists(select 1 from pg_stat_activity where {Owned(Preview)} and pid={pid})", token),
                "The held session did not match the native old-deployment role and database.");
            try
            {
                CheckFenced(sessions);
                throw new InvalidOperationException("P06 fence verifier accepted NOLOGIN alone.");
            }
            catch (InvalidOperationException error) when (error.Message.StartsWith("P06.ActiveWriter:", StringComparison.Ordinal))
            {
                Write("omit-termination-rejected", new { pid, sessions, error.Message });
            }
            await CompleteFenceAsync(Preview);
            await held.SendAsync("commit");
            await held.ExpectAsync("writer-commit-rejected", token);
            await held.JoinAsync(token);
        }
        Require(await Native.ScalarAsync<long>(Admin(Preview), "select count(*) from p06_preview.p06_fence_marker", token) == 0,
            "The old fenced transaction committed its staged marker.");
        Require(oldFrame == await FrameAsync(Preview, "preview-fenced"), "Preview committed rows changed during the fence.");
        await ArchiveAsync(Preview, "/tmp/p06-preview.dump");
        await CreateSchemaAsync(Candidate);

        var empty = await FrameAsync(Candidate, "candidate-empty");
        Require(await Native.ScalarAsync<long>(Admin(Candidate),
            "select count(*) from pg_tables where schemaname='p06_candidate'", token) == 0, "Candidate schema already contained tables.");
        await InvokeAsync(Candidate, ["reject-catalog"]);
        Require(empty == await FrameAsync(Candidate, "candidate-catalog-rejected"), "Rejected catalog changed the fresh store.");
        await InvokeAsync(Candidate, ["preflight"]);
        await CheckCandidateEmptyAsync();
        await CheckMigrationAsync();
        await InvokeAsync(Candidate, ["reject-preview-projection", old.Workflow, old.Dag]);
        var initialized = await FrameAsync(Candidate, "candidate-ready-without-admission");

        await FenceAsync(Candidate);
        await SetLoginAsync(Preview, true);
        await InvokeAsync(Preview, ["preflight"]);
        Same(old, Receipt(await InvokeAsync(Preview, ["observe", old.Workflow, old.Dag]), "observed"));
        Require(oldFrame == await FrameAsync(Preview, "preview-rollback"), "Pre-admission rollback changed prior work.");
        await FenceAsync(Preview);
        await SetLoginAsync(Candidate, true);
        await CheckCandidateEmptyAsync();
        Require(initialized == await FrameAsync(Candidate, "candidate-ready-after-rollback"),
            "Candidate changed before its first admitted work.");

        var current = Receipt(await InvokeAsync(Candidate, ["admit"]), "admitted");
        Require(current.Workflow != old.Workflow && current.Dag != old.Dag &&
                !current.Children.Intersect(old.Children).Any(), "Candidate reused preview identities.");
        var committed = await FrameAsync(Candidate, "candidate-drained");
        await InvokeAsync(Candidate, ["reject-binding", current.Dag, current.WorkflowFingerprint, current.DagFingerprint]);
        Require(committed == await FrameAsync(Candidate, "candidate-after-incompatible-binding"),
            "Incompatible bindings changed the committed native frame.");
        Same(current, Receipt(await InvokeAsync(Candidate, ["observe", current.Workflow, current.Dag]), "observed"));

        await FenceAsync(Candidate);
        Require(committed == await FrameAsync(Candidate, "candidate-fenced"), "Candidate changed while fencing the drained source.");
        const string backup = "/tmp/p06-candidate.dump";
        await ArchiveAsync(Candidate, backup);
        await PrepareAsync(Restored, createSchema: false);
        await InvokeAsync(Restored, ["connect", "allowed"]);
        await InvokeAsync(Restored, ["connect", "42501"], Candidate.Database);
        await Native.ExecuteAsync(admin, $"grant create on database {Restored.Database} to {Restored.Role}", token);
        await Native.DockerAsync(container, token, "pg_restore", "-U", "postgres", "-d", Restored.Database,
            "--no-owner", "--no-privileges", "--single-transaction", "--exit-on-error", "--role=" + Restored.Role, backup);
        await Native.ExecuteAsync(admin, $"revoke create on database {Restored.Database} from {Restored.Role}", token);
        Require(committed == await FrameAsync(Restored, "candidate-restored"),
            "Restored schema differs from the fenced same-version backup.");
        Require(committed == await FrameAsync(Candidate, "candidate-source-no-suffix"),
            "The fenced source acquired a post-backup suffix.");
        Require(oldFrame == await FrameAsync(Preview, "preview-retained"), "Candidate changed retained preview state.");
        await InvokeAsync(Restored, ["preflight"]);
        Same(current, Receipt(await InvokeAsync(Restored, ["observe", current.Workflow, current.Dag]), "observed"));
        await FenceAsync(Restored);
        Require(committed == await FrameAsync(Restored, "candidate-restored-and-reopened"), "Same-version reopen changed restored rows.");
        Write("cutover-passed", new { preview = old, candidate = current, original = oldFrame, restored = committed });
    }

    private Task<string> FrameAsync(Store store, string phase) => Native.FrameAsync(Admin(store), store.Schema, phase, token);
    private string Admin(Store store) => Native.Connect(admin, store.Database);
    private string Owner(Store store, string? database = null) =>
        Native.Connect(admin, database ?? store.Database, store.Role, store.Password);

    private async Task PrepareAsync(Store store, bool createSchema)
    {
        await Native.ExecuteAsync(admin, $"create role {store.Role} login password '{store.Password}' nosuperuser nocreatedb nocreaterole noinherit", token);
        await Native.ExecuteAsync(admin, $"create database {store.Database}", token);
        await Native.ExecuteAsync(admin, $"revoke all on database {store.Database} from public; grant connect on database {store.Database} to {store.Role}", token);
        if (createSchema)
            await CreateSchemaAsync(store);
    }

    private Task CreateSchemaAsync(Store store) =>
        Native.ExecuteAsync(Admin(store), $"create schema {store.Schema} authorization {store.Role}", token);

    private Task SetLoginAsync(Store store, bool allowed) =>
        Native.ExecuteAsync(admin, $"alter role {store.Role} {(allowed ? "login" : "nologin")}", token);
    private static string Owned(Store store) => $"usename='{store.Role}' and datname='{store.Database}' and backend_type='client backend'";
    private Task<long> SessionsAsync(Store store) =>
        Native.ScalarAsync<long>(admin, $"select count(*) from pg_stat_activity where {Owned(store)}", token);

    private static void CheckFenced(long sessions) =>
        Require(sessions == 0, $"P06.ActiveWriter: {sessions} old deployment sessions remain.");

    private async Task FenceAsync(Store store)
    {
        await SetLoginAsync(store, false);
        await CompleteFenceAsync(store);
        await InvokeAsync(store, ["connect", "28000"]);
    }

    private async Task CompleteFenceAsync(Store store)
    {
        Require(await Native.ScalarAsync<bool>(admin,
            $"select coalesce(bool_and(pg_terminate_backend(pid,5000)),true) from pg_stat_activity where {Owned(store)}", token),
            "Could not terminate every application connection.");
        CheckFenced(await SessionsAsync(store));
        Require(await Native.ScalarAsync<long>(admin,
            $"select count(*) from pg_prepared_xacts where database='{store.Database}'", token) == 0,
            "A prepared transaction survived the deployment fence.");
        Write("writer-fenced", new { store.Database, store.Role, sessions = 0, preparedTransactions = 0 });
    }

    private async Task ArchiveAsync(Store store, string path)
    {
        await Native.DockerAsync(container, token, "pg_dump", "-U", "postgres", "-d", store.Database, "-Fc", "-n", store.Schema, "-f", path);
        var digest = (await Native.DockerAsync(container, token, "sha256sum", path)).Split(' ')[0];
        var manifest = await Native.DockerAsync(container, token, "pg_restore", "-l", path);
        Require(digest.Length == 64 && digest.All(char.IsAsciiHexDigit) &&
                manifest.Contains($"TABLE DATA {store.Schema} orcacore_checkpoints ", StringComparison.Ordinal) &&
                manifest.Contains($"TABLE DATA {store.Schema} dag_runs ", StringComparison.Ordinal), "Incomplete backup receipt.");
        Write("schema-backup", new { store.Database, store.Schema, digest, manifest });
    }

    private async Task CheckCandidateEmptyAsync()
    {
        Require(await Native.ScalarAsync<long>(Admin(Candidate), """
            select (select count(*) from p06_candidate.orcacore_events)
              + (select count(*) from p06_candidate.orcacore_checkpoints)
              + (select count(*) from p06_candidate.orcacore_start_idempotency)
              + (select count(*) from p06_candidate.dag_runs)
              + (select count(*) from p06_candidate.orcacore_resource_governance_records)
              + (select count(*) from p06_candidate.orcacore_outbox)
            """, token) == 0, "The candidate arrived with persisted work.");
    }

    private async Task CheckMigrationAsync()
    {
        const string initial = "p06_candidate.orcacore_schema_migrations where migration_id='001_initial'";
        var original = await Native.ScalarAsync<string>(Admin(Candidate), $"select content_hash from {initial}", token);
        Require(original.Length == 64 && original.All(char.IsAsciiHexDigit), "Unexpected stored initial migration digest.");
        async Task UpdateAsync(string digest) =>
            Require(await Native.ExecuteAsync(Admin(Candidate), $"""
                update p06_candidate.orcacore_schema_migrations set content_hash='{digest}' where migration_id='001_initial'
                """, token) == 1, "Expected one migration digest.");
        var incompatible = new string(original[0] == '0' ? '1' : '0', 64);
        var initialFrame = await FrameAsync(Candidate, "matching-migration");
        await UpdateAsync(incompatible);
        var corrupt = await FrameAsync(Candidate, "incompatible-migration");
        await InvokeAsync(Candidate, ["reject-migration"]);
        Require(corrupt == await FrameAsync(Candidate, "rejected-migration"), "Failed migration changed the native frame.");
        await UpdateAsync(original);
        await InvokeAsync(Candidate, ["preflight"]);
        Require(initialFrame == await FrameAsync(Candidate, "restored-migration"), "Restored readiness changed the native frame.");
    }

    private static RunReceipt Receipt(IReadOnlyDictionary<string, JsonElement> rows, string phase) =>
        rows[phase].Deserialize<RunReceipt>() ?? throw new InvalidOperationException("Missing result receipt.");

    private static void Same(RunReceipt original, RunReceipt observed) =>
        Require(original with { Children = observed.Children } == observed && original.Children.SequenceEqual(observed.Children),
            "Reopening the original version changed recorded identities, output or plan binding.");

    private Child Launch(Store store, string[] args, string? database = null) =>
        new(store.App, Owner(store, database), store.Schema, args);

    private async Task<IReadOnlyDictionary<string, JsonElement>> InvokeAsync(Store store, string[] args, string? database = null)
    {
        Write("installed-command", new { store.Role, database = database ?? store.Database, store.Schema, args });
        await using var child = Launch(store, args, database);
        return await child.JoinAsync(token);
    }
}
