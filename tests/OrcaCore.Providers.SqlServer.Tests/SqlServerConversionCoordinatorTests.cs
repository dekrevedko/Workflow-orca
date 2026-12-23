using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.SqlClient;
using OrcaCore.ProviderCertification;
using OrcaCore.Abstractions.Providers;
using OrcaCore.Providers.SqlServer.Internal;
using OrcaCore.Providers.SqlServer.Internal.Conversion;
using OrcaCore.Runtime.Protocol.ResourceGovernance;
using OrcaCore.TestSupport;
using Xunit;

namespace OrcaCore.Providers.SqlServer.Tests;

[Trait(Traits.Container, "SqlServer")]
[Collection(SqlServerCollection.Name)]
public sealed class SqlServerConversionCoordinatorTests(SqlServerContainerFixture database)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Evidence(string label) => Hash(Encoding.UTF8.GetBytes(label));
    private string Connection(string db) => new SqlConnectionStringBuilder(database.ConnectionString)
        { InitialCatalog = db, Pooling = false }.ConnectionString;

    [Fact]
    public async Task CommandRequiresBoundProofBeforeAnyConnection()
    {
        Assert.Equal(64, await CutoverCommand.RunAsync([]));
        Assert.Equal(2, await CutoverCommand.RunAsync(["apply", "absent.json", new string('0', 64)]));
    }

    private async Task<(int Code, string Output)> CommandAsync(params string[] args)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        start.ArgumentList.Add(typeof(CutoverCommand).Assembly.Location);
        start.ArgumentList.Add("--cutover");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        start.Environment["ORCACORE_CUTOVER_CONNECTION_STRING"] = database.ConnectionString;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(Token);
        var errors = process.StandardError.ReadToEndAsync(Token);
        await process.WaitForExitAsync(Token);
        var diagnostics = await errors;
        Assert.DoesNotContain(new SqlConnectionStringBuilder(database.ConnectionString).Password, diagnostics, StringComparison.Ordinal);
        return (process.ExitCode, await output);
    }

    private async Task<object?> Sql(string db, string statement, params (string Key, object Value)[] values)
    {
        await using var connection = new SqlConnection(Connection(db));
        await connection.OpenAsync(Token);
        await using var command = new SqlCommand(statement, connection) { CommandTimeout = 120 };
        foreach (var (key, value) in values) command.Parameters.AddWithValue(key, value);
        return await command.ExecuteScalarAsync(Token);
    }

    private async Task<(CutoverLocation Location, IReadOnlyDictionary<Guid,long> Heads)> CreateAsync()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var source = "legacy" + suffix;
        var restored = "backup" + suffix;
        var target = "candidate" + suffix;
        const string schema = "old_store";
        var login = "writer" + suffix;
        await Sql("master", $"create database [{source}]");
        await Sql("master", $"create database [{target}]");
        await Sql("master", $"alter database [{target}] set restricted_user with no_wait");
        await Sql("master", $"create login [{login}] with password='OrcaCore!123'");
        await Sql(source, $"create user [{login}] for login [{login}]; alter role db_datawriter add member [{login}];");
        var old = await SqlServerConversionFixture.CreateLegacyAsync(Connection(source), schema, Token);
        var (dagRows, heads) = await SqlServerConversionDagTests.SeedDagAsync(Connection(source), schema, Token);
        var snapshot = SqlServerWorkflowStore.ReadSnapshot(await SqlServerConversionWorkflowTests.SeedAsync(Token));
        var raw = WorkflowRecord.Json(snapshot with
        {
            Outbox = [..snapshot.Outbox, ..SqlServerWorkflowStore.ReadSnapshot(dagRows).Outbox]
        });
        var instance = Assert.Single(snapshot.Streams).InstanceId;
        var pools = new SqlServerResourcePoolStateEngine();
        await pools.UpsertPoolAsync(new ResourcePoolDefinition("db", 2, TimeSpan.FromHours(1)), Token);
        var grant = await pools.AcquireAsync(new(instance, "protected", [new("db", 1)], DateTimeOffset.UnixEpoch, null)
            { ProtectionToken = LeaseProtectionToken.Parse("preserve-owner") }, Token);
        Assert.Equal(ResourcePoolAcquireStatus.Granted, grant.Status);
        var governance = new SqlServerResourceGovernanceStateEngine();
        var bytes = "governance-origin"u8.ToArray();
        await governance.AppendAsync(ResourceGovernancePartitionId.Create("pool-test"), 0,
            [ResourceGovernanceRecord.FromPersisted(1, ResourceGovernanceRecord.V1Format, bytes, Hash(bytes))], Token);
        await Sql(source, $"""
            insert [{schema}].orcacore_provider_state values
                (N'workflow',7,2,@workflow,sysdatetimeoffset()),
                (N'resource-pools',9,2,@pools,sysdatetimeoffset()),
                (N'resource-governance',13,2,@governance,sysdatetimeoffset());
            insert [{schema}].orcacore_instance_authority values (@id,null,@authority);
            insert [{schema}].orcacore_contract_bindings values (hashbytes('SHA2_256',@binding),@binding,N'canonical');
            """, ("@workflow", raw), ("@pools", WorkflowRecord.Json(pools.Capture())),
            ("@governance", WorkflowRecord.Json(governance.Capture())),
            ("@id", instance.Value), ("@authority", SqlServerConversionAuthorityTests.Empty(old, instance.Value)),
            ("@binding", Encoding.Unicode.GetBytes("binding/Key ")));
        await Sql("master", $"alter login [{login}] disable");
        await Sql("master", $"alter database [{source}] set restricted_user with no_wait");
        await Sql("master", $"alter database [{source}] set read_only with no_wait");
        const string path = "/var/opt/mssql/data/";
        await Sql("master", $"backup database [{source}] to disk=N'{path}{source}.bak' with copy_only,checksum");
        await Sql("master", $"""
            restore database [{restored}] from disk=N'{path}{source}.bak'
              with checksum,recovery,restricted_user,
              move N'{source}' to N'{path}{restored}.mdf',move N'{source}_log' to N'{path}{restored}.ldf'
            """);
        return (new(source, restored, target, schema), heads);
    }

    private static (byte[] Bytes, string Digest) Review(ConversionManifest draft, long ceiling = 900)
    {
        var proof = draft with
        {
            WorkerHighWater = ceiling,
            ProviderFloor = DateTimeOffset.UtcNow,
            WriterInventoryDigest = Evidence("disabled fixture login; no other writers"),
            WorkerHighWaterDigest = Evidence("independent worker ceiling"),
            DagInventoryDigest = Evidence("separate fixture heads"),
            Retirement = new(draft.Retirement.Claims.Select(c => c with
            {
                Disposition = c.Kind == "publication" ? "safe-to-retry" : "retired",
                Evidence = Evidence("verified fixture retirement " + c.Identity)
            }).ToArray())
        };
        var manifest = JsonSerializer.SerializeToUtf8Bytes(proof, CutoverCommand.Strict);
        return (manifest, Hash(manifest));
    }

    [Fact]
    public async Task PopulatedRestore_RetriesEachBoundary_AndInspectsLostCommitReply()
    {
        var (location, heads) = await CreateAsync();
        var operation = new ConversionCoordinator(database.ConnectionString);
        var draft = await operation.InspectAsync(location, Token);
        var reviewed = Review(draft with { TrustedDagHeads = heads });
        Task<PublicationReceipt> Run(ConversionCut cut = ConversionCut.None, bool status = false) =>
            new ConversionCoordinator(database.ConnectionString, cut).ExecuteAsync(reviewed.Bytes, reviewed.Digest, status, Token);
        foreach (var cut in Enum.GetValues<ConversionCut>().Where(cut => cut != ConversionCut.None))
        {
            var interrupted = await Assert.ThrowsAsync<IOException>(() => Run(cut));
            Assert.Contains(cut.ToString(), interrupted.Message, StringComparison.Ordinal);
            if (cut == ConversionCut.AfterCommit) break;
            if (cut == ConversionCut.BeforeCreate)
            {
                Assert.Equal(0, await Sql(location.Target, "select count(*) from sys.tables where is_ms_shipped=0"));
                continue;
            }
            await Assert.ThrowsAsync<InvalidDataException>(() => Run(status: true));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new SqlServerStateDocumentStore(Connection(location.Target), location.Schema).InitializeAsync(Token));
            Assert.Equal(0, await Sql(location.Target, $"select count(*) from [{location.Schema}].orcacore_workflow_records"));
        }
        var receipt = await Run(status: true);
        Assert.NotEqual(receipt.Source, receipt.Target);
        Assert.Equal("verified", receipt.Status);
        await Assert.ThrowsAsync<InvalidDataException>(() => Run());
        var documents = new SqlServerStateDocumentStore(Connection(location.Target), location.Schema);
        await documents.InitializeAsync(Token);
        var pool = new SqlServerResourcePoolStore(documents);
        Assert.Equal(1, (await pool.GetPoolAsync("db", Token)).Value.AvailableCapacity);
        var fresh = new SqlServerWorkflowStore(documents, TimeProvider.System);
        Assert.True((await fresh.AppendAsync(ProviderNativeFaultCertification.WorkflowBatch(), Token)).IsSuccess);
        Assert.Equal(901L, await Sql(location.Target, $"select max(worker_turn) from [{location.Schema}].orcacore_workflow_records"));
        Assert.Equal(2L, await Sql(location.Target, $"select high_water from [{location.Schema}].orcacore_acceptance"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Run(status: true));
        await Assert.ThrowsAsync<InvalidDataException>(() => Run());
    }

    [Fact]
    public async Task MaintenanceExecutable_FencesWriters_AndPublishesOnlyOneReviewedPlan()
    {
        var (location, heads) = await CreateAsync();
        var args = new[] { "inspect", location.Source, location.Restored, location.Target, location.Schema };
        var initial = await CommandAsync(args);
        Assert.Equal(0, initial.Code);
        var draft = JsonSerializer.Deserialize<ConversionManifest>(initial.Output, CutoverCommand.Strict)!;
        var login = Assert.Single(draft.Backup.DisabledLogins);
        var before = await Sql(location.Source, $"select payload_json from [{location.Schema}].orcacore_provider_state where state_key='workflow'");
        await Sql("master", $"alter login [{login}] enable");
        Assert.Equal(2, (await CommandAsync(args)).Code);
        var writerString = new SqlConnectionStringBuilder(Connection("master")) { UserID = login, Password = "OrcaCore!123" }.ConnectionString;
        await using (var held = new SqlConnection(writerString))
        {
            await held.OpenAsync(Token);
            await Sql("master", $"alter login [{login}] disable");
            Assert.Equal(2, (await CommandAsync(args)).Code);
        }
        await using (var excluded = new SqlConnection(writerString))
        {
            var error = await Assert.ThrowsAsync<SqlException>(() => excluded.OpenAsync(Token));
            Assert.Equal(18470, error.Number); // Login is disabled.
        }
        var write = await Assert.ThrowsAsync<SqlException>(() =>
            Sql(location.Source, $"update [{location.Schema}].orcacore_provider_state set state_revision=8"));
        Assert.Equal(3906, write.Number);

        var reviewed = Review(draft with { TrustedDagHeads = heads }, 1);
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, reviewed.Bytes, Token);
            Assert.Equal(2, (await CommandAsync("apply", path, Evidence("wrong reviewed bytes"))).Code);
            var cut = new ConversionCoordinator(database.ConnectionString, ConversionCut.AfterSequence);
            await Assert.ThrowsAsync<IOException>(() => cut.ExecuteAsync(reviewed.Bytes, reviewed.Digest, false, Token));
            var result = await CommandAsync("apply", path, reviewed.Digest);
            Assert.Equal(0, result.Code);
            var receipt = JsonSerializer.Deserialize<PublicationReceipt>(result.Output, CutoverCommand.Strict)!;
            Assert.Equal("published", receipt.Status);
            Assert.Equal(reviewed.Digest, receipt.Manifest);
            Assert.Equal(2, (await CommandAsync("apply", path, reviewed.Digest)).Code);
            var status = await CommandAsync("status", path, reviewed.Digest);
            Assert.Equal(0, status.Code);
            Assert.Equal(receipt with { Status = "verified" }, JsonSerializer.Deserialize<PublicationReceipt>(status.Output, CutoverCommand.Strict));
            Assert.Equal(2L, await Sql(location.Target, $"select next value for [{location.Schema}].orcacore_worker_turn"));
            Assert.Equal(2, (await CommandAsync("status", path, reviewed.Digest)).Code);
            Assert.Equal(before, await Sql(location.Source, $"select payload_json from [{location.Schema}].orcacore_provider_state where state_key='workflow'"));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task SourceProofDamage_BlocksTheTargetAcrossRetry()
    {
        var (location, heads) = await CreateAsync();
        var operation = new ConversionCoordinator(database.ConnectionString);
        var draft = await operation.InspectAsync(location, Token);
        var reviewed = Review(draft with { TrustedDagHeads = heads });
        var plan = JsonSerializer.Deserialize<ConversionManifest>(reviewed.Bytes, CutoverCommand.Strict)!;
        async Task Reject(ConversionManifest changed)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(changed, CutoverCommand.Strict);
            await Assert.ThrowsAsync<InvalidDataException>(() => operation.ExecuteAsync(bytes, Hash(bytes), false, Token));
        }

        await Reject(plan with { Version = 2 });
        await Reject(plan with { WriterInventoryDigest = "" });
        await Reject(plan with { DagInventoryDigest = new string('0', 64) });
        await Reject(plan with { WorkerHighWaterDigest = "" });
        await Reject(plan with { Backup = plan.Backup with { BackupSet = Guid.NewGuid() } });
        await Reject(plan with { Backup = plan.Backup with { LastLsn = plan.Backup.LastLsn + 1 } });
        await Reject(plan with { Backup = plan.Backup with { SourceDigest = Evidence("unrelated snapshot") } });
        await Reject(plan with { Backup = plan.Backup with { DisabledLogins = [] } });
        await Reject(plan with { Location = location with { Restored = location.Source } });
        var duplicate = Encoding.UTF8.GetBytes("{\"version\":1," + Encoding.UTF8.GetString(reviewed.Bytes)[1..]);
        await Assert.ThrowsAsync<JsonException>(() => operation.ExecuteAsync(duplicate, Hash(duplicate), false, Token));
        Assert.Equal(0, await Sql(location.Target, "select count(*) from sys.tables where is_ms_shipped=0"));

        var boot = new ConversionCoordinator(database.ConnectionString, ConversionCut.AfterCreate);
        await Assert.ThrowsAsync<IOException>(() => boot.ExecuteAsync(reviewed.Bytes, reviewed.Digest, false, Token));
        await Reject(plan with { WorkerHighWater = plan.WorkerHighWater + 1 });
        var marker = $"[{location.Schema}].orcacore_activation";
        var provider = $"[{location.Schema}].orcacore_provider_state";
        await Sql(location.Target, $"insert {provider} values('resource-pools',0,2,'{{}}',sysdatetimeoffset())");
        await Reject(plan);
        Assert.Equal(1, await Sql(location.Target, $"select count(*) from {provider}"));
        await Sql(location.Target, $"delete {provider}");
        await Sql("master", $"alter database [{location.Restored}] set read_write with no_wait");
        await Reject(plan);
        await Sql(location.Restored, $"update {provider} set state_revision=state_revision+1 where state_key='workflow'");
        await Sql("master", $"alter database [{location.Restored}] set read_only with no_wait");
        var mismatch = await Assert.ThrowsAsync<InvalidDataException>(() => operation.InspectAsync(location, Token));
        Assert.Contains("Restore bytes differ", mismatch.Message, StringComparison.Ordinal);

        await Sql("master", $"alter database [{location.Source}] set read_write with no_wait");
        await Sql(location.Source, $"update [{location.Schema}].orcacore_migrations set content_digest=replicate('0',64)");
        await Sql("master", $"alter database [{location.Source}] set read_only with no_wait");
        var unsupported = await Assert.ThrowsAsync<InvalidDataException>(() => operation.InspectAsync(location, Token));
        Assert.Contains("journal", unsupported.Message, StringComparison.Ordinal);
        await Sql("master", $"alter database [{location.Source}] set read_write with no_wait");
        await Sql(location.Source, $"alter table {provider} nocheck constraint ck_orcacore_recovery_v1");
        await Sql("master", $"alter database [{location.Source}] set read_only with no_wait");
        var shape = await Assert.ThrowsAsync<SqlException>(() => operation.InspectAsync(location, Token));
        Assert.Equal(51000, shape.Number);
        Assert.Equal(1, await Sql(location.Target, $"select count(*) from {marker} where seal is null and reconciliation_digest is null"));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new SqlServerStateDocumentStore(Connection(location.Target), location.Schema).InitializeAsync(Token));
    }

    private async Task WithResourcesAsync(string key, Func<InstanceId, Func<string, Task>, Task> test)
    {
        var db = SqlServerContainerFixture.CreateSchemaName();
        await Sql("master", $"create database [{db}]");
        await SqlServerConversionFixture.CreateLegacyAsync(Connection(db), "conversion", Token);
        var raw = await SqlServerConversionWorkflowTests.SeedAsync(Token);
        await Sql(db, """
            insert [conversion].orcacore_provider_state values
                (N'workflow',1,2,@raw,sysdatetimeoffset()), (@key,1,2,N'{}',sysdatetimeoffset())
            """, ("@raw", raw), ("@key", key));
        await using var connection = new SqlConnection(Connection(db));
        await connection.OpenAsync(Token);
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, Token);
        var source = new OfflineStore(connection, tx, "[conversion].");
        async Task Read(string payload)
        {
            await using var command = source.Command("""
                update [conversion].orcacore_provider_state set payload_json=@payload where state_key=@key
                """);
            command.Parameters.AddWithValue("@key", key);
            command.Parameters.AddWithValue("@payload", payload);
            Assert.Equal(1, await command.ExecuteNonQueryAsync(Token));
            await LegacyDocuments.ReadAsync(source, 100, Token);
        }
        await test(Assert.Single(SqlServerWorkflowStore.ReadSnapshot(raw).Streams).InstanceId, Read);
    }

    [Fact]
    public Task ExpiredPoolTicket_RetainsOriginalAlongsideLiveAndReleasedCopiesAndSurvivesPurge() =>
        WithResourcesAsync("resource-pools", async (instance, read) =>
        {
            var pool = new SqlServerResourcePoolStateEngine();
            var now = DateTimeOffset.UnixEpoch;
            await pool.UpsertPoolAsync(new ResourcePoolDefinition("db", 2, TimeSpan.FromHours(1)), Token);
            await pool.AcquireAsync(new(instance, "writer", [new("db", 2)], now, null)
                { ProtectionToken = LeaseProtectionToken.Parse("protected") }, Token);
            await read(WorkflowRecord.Json(pool.Capture()));
            await pool.ExpireTicketsAsync(now.AddHours(1), Token);
            var marked = pool.Capture();
            Assert.True(Assert.Single(marked.Tickets).ReviewMarked);
            var original = Assert.Single(marked.ExpiredTickets);
            Assert.False(original.Ticket.ReviewMarked);
            await read(WorkflowRecord.Json(marked));
            Task Reject(params ResourcePoolExpiredTicket[] expired) =>
                Assert.ThrowsAsync<InvalidDataException>(() => read(WorkflowRecord.Json(pool.Capture() with { ExpiredTickets = expired })));
            await Reject(original, original);
            await Reject(original with { Ticket = original.Ticket with { HolderKey = "another" } });
            await Reject(original with { ExpiredAt = now });
            await Reject();
            await pool.ReleaseAsync(new(instance, "writer", now.AddHours(2)), Token);
            Assert.True(Assert.Single(Assert.Single(pool.Capture().ReleaseEvidence).ReleasedTickets).ReviewMarked);
            await read(WorkflowRecord.Json(pool.Capture()));
            await Reject(original with { Ticket = original.Ticket with { TicketId = Guid.NewGuid() } });
            await Reject(original with { Ticket = original.Ticket with { Count = 1 } });
            await pool.PurgeReleaseEvidenceAsync(instance, Token);
            Assert.Empty(pool.Capture().ReleaseEvidence);
            Assert.Single(pool.Capture().ExpiredTickets);
            await read(WorkflowRecord.Json(pool.Capture()));
            await Reject(original, original with { Ticket = original.Ticket with { TicketId = Guid.NewGuid() } });
        });

    [Fact]
    public Task ChecksummedAccounting_ValidatesEachReservationConfirmationWaiterAndResizeReceipt() =>
        WithResourcesAsync("resource-governance", async (instance, read) =>
        {
            var now = DateTimeOffset.UnixEpoch;
            var ticket = new
            {
                TicketId = Guid.NewGuid().ToString("N"), PoolName = "db", Units = 2, InstanceId = instance.ToString(),
                HolderKey = "writer", AcquiredAt = now, ExpiresAt = (DateTimeOffset?)null, FiberOccurrence = "fiber",
                ScopeOccurrence = (string?)null, ProviderGeneration = 1, ReviewDeadline = now.AddHours(1),
                ReviewMarked = false, ProtectionToken = "protected"
            };
            var proof = new
            {
                Store = Guid.NewGuid(), ticket.InstanceId, Generation = 0, ObligationId = "lease", ticket.FiberOccurrence,
                ScopeOccurrence = "root", ticket.HolderKey, ticket.ProtectionToken, WorkflowVersion = 11, GovernanceVersion = 1,
                Requirements = new[] { new { ticket.PoolName, ticket.Units } }, Tickets = new[] { ticket }
            };
            var waiter = new
            {
                WaiterId = Guid.NewGuid().ToString("N"), InstanceId = Guid.NewGuid(), HolderKey = "reader",
                Requirements = new[] { new { ticket.PoolName, Units = 1 } }, RequestedAt = now, ticket.ExpiresAt,
                ticket.FiberOccurrence, ticket.ScopeOccurrence, ProtectionToken = (string?)null
            };
            var snapshot = new DurableResourcePoolSnapshot(ResourcePoolName.Create("db"), 1, 2, 1, 1, ticket.ReviewDeadline);
            var state = JsonSerializer.SerializeToNode(new
            {
                Pools = new[] { new { Name = "db", CreationCapacity = 2, CurrentCapacity = 1, ReviewAfterTicks = TimeSpan.TicksPerHour, NextProviderGeneration = 1 } },
                Tickets = new[] { ticket }, Waiters = new[] { waiter }, ExpiredTickets = Array.Empty<int>(),
                ResizeOperations = new[] { new { OperationId = "shrink", ticket.PoolName, Capacity = 1, Snapshot = snapshot } },
                ConfirmationBindings = Array.Empty<int>(), ReleaseEvidence = Array.Empty<int>(),
                ReservationProvenance = new[] { proof }, OwnershipConfirmations = Array.Empty<int>()
            })!;
            static ResourceGovernanceRecord Record(long version, string payload)
            {
                var bytes = Encoding.UTF8.GetBytes(payload);
                return ResourceGovernanceRecord.FromPersisted(version, ResourceGovernanceRecord.V1Format, bytes, Hash(bytes));
            }
            static string Envelope(JsonNode state) =>
                JsonSerializer.Serialize(new { Kind = "state-committed", Operation = "lease-granted", State = state });
            static string Ledger(params ResourceGovernanceRecord[] records) =>
                WorkflowRecord.Json(new { streams = new[] { new { partitionId = "managed", records } } });
            var first = Record(1, Envelope(state));
            var confirmed = state.DeepClone();
            confirmed["OwnershipConfirmations"] = JsonSerializer.SerializeToNode(new[] { proof with { WorkflowVersion = 12, GovernanceVersion = 2 } });
            await read(Ledger(first, Record(2, Envelope(confirmed))));
            Task Reject(Action<JsonNode> mutate)
            {
                var invalid = confirmed.DeepClone();
                mutate(invalid);
                return Assert.ThrowsAsync<InvalidDataException>(() => read(Ledger(first, Record(2, Envelope(invalid)))));
            }
            await Reject(s => s["OwnershipConfirmations"]![0]!["Store"] = Guid.NewGuid());
            await Reject(s => s["OwnershipConfirmations"]![0]!["WorkflowVersion"] = 11);
            await Reject(s => s["OwnershipConfirmations"]![0]!["GovernanceVersion"] = 1);
            await Reject(s => s["OwnershipConfirmations"]![0]!["ObligationId"] = "other");
            await Reject(s => s["OwnershipConfirmations"]![0]!["Tickets"]![0]!["TicketId"] = Guid.NewGuid().ToString("N"));
            await Reject(s => s["ReservationProvenance"]![0]!["Tickets"]![0]!["AcquiredAt"] = now.AddMinutes(1));
            await Reject(s => s["ReservationProvenance"]![0]!["Tickets"]![0]!["ScopeOccurrence"] = "other");
            await Reject(s => s["ReservationProvenance"]![0]!["Generation"] = -1);
            await Reject(s => s["ReservationProvenance"]![0]!["Tickets"]![0]!["ProviderGeneration"] = 0);
            await Reject(s => s["ReservationProvenance"]![0]!.AsObject().Remove("Generation"));
            await Reject(s => s["Waiters"]![0]!["WaiterId"] = Guid.NewGuid().ToString("D"));
            await Reject(s => s["Waiters"]![0]!["InstanceId"] = Guid.Empty);
            await Reject(s => s["Waiters"]![0]!["HolderKey"] = " ");
            await Reject(s => s["Waiters"]![0]!["Requirements"]!.AsArray().Add(JsonSerializer.SerializeToNode(waiter.Requirements[0])));
            await Reject(s => s["ResizeOperations"]![0]!["Snapshot"]!["ResizeDebt"] = 0);
            await Reject(s => s["ResizeOperations"]![0]!["Snapshot"]!["Name"] = "different");
            await Reject(s => s["ResizeOperations"]![0]!["Snapshot"]!["QueuedRequestCount"] = -1);
            await Reject(s => s["ExpiredTickets"]!.AsArray().Add(JsonSerializer.SerializeToNode(new { TicketId = "bad", ExpiredAt = now })));
            await Reject(s => s["Tickets"]![0]!["HolderKey"] = "");
            await Reject(s => s["Tickets"]![0]!["Units"] = 1);
            await Reject(s => s["Tickets"]!.AsArray().Clear());
            await Reject(s => s["ConfirmationBindings"]!.AsArray().Add(JsonSerializer.SerializeToNode(new
                { ConfirmationId = "accepted", ProtectionToken = " " })));
            await Reject(s => s["Waiters"]![0] = null);
            var released = confirmed.DeepClone();
            released["Tickets"]!.AsArray().Clear();
            released["ReservationProvenance"]!.AsArray().Clear();
            released["OwnershipConfirmations"]!.AsArray().Clear();
            released["ReleaseEvidence"] = JsonSerializer.SerializeToNode(new[]
            {
                new { ticket.InstanceId, ticket.HolderKey, ticket.ProtectionToken, ReleasedAt = now.AddHours(2),
                    ConfirmationId = (string?)null, ReleasedTickets = new[] { ticket } }
            });
            var second = Record(2, Envelope(confirmed));
            await read(Ledger(first, second, Record(3, Envelope(released))));
            released["ReleaseEvidence"]![0]!["HolderKey"] = "unrelated";
            await Assert.ThrowsAsync<InvalidDataException>(() => read(Ledger(first, second, Record(3, Envelope(released)))));
            var bad = state.DeepClone();
            bad["Waiters"]![0]!["HolderKey"] = "";
            await Assert.ThrowsAsync<InvalidDataException>(() => read(Ledger(Record(1, "  " + Envelope(bad)), Record(2, Envelope(confirmed)))));
            await Assert.ThrowsAsync<InvalidDataException>(() => read(Ledger(first, Record(2, "opaque"))));
            await Assert.ThrowsAsync<InvalidDataException>(() => read(Ledger(first).Replace(
                ResourceGovernanceRecord.V1Format, "orcacore-resource-governance-v0", StringComparison.Ordinal)));
            await Assert.ThrowsAsync<InvalidDataException>(() => read(Ledger(Record(1,
                Envelope(state).Replace("state-committed", "state-obsolete", StringComparison.Ordinal)))));
        });

    [Fact]
    public async Task RawResourcesAndCatalog_RequireConservationAndOriginalBindings()
    {
        var db = SqlServerContainerFixture.CreateSchemaName();
        await Sql("master", $"create database [{db}]");
        const string schema = "conversion";
        await SqlServerConversionFixture.CreateLegacyAsync(Connection(db), schema, Token);
        var raw = await SqlServerConversionWorkflowTests.SeedAsync(Token);
        var instance = Assert.Single(SqlServerWorkflowStore.ReadSnapshot(raw).Streams).InstanceId;
        var pool = new SqlServerResourcePoolStateEngine();
        await pool.UpsertPoolAsync(new ResourcePoolDefinition("db", 2, TimeSpan.FromHours(1)), Token);
        await pool.AcquireAsync(new(instance, "writer", [new("db", 2)], DateTimeOffset.UnixEpoch, null), Token);
        var pools = WorkflowRecord.Json(pool.Capture());
        static string Accounting(int capacity)
        {
            var state = new
            {
                Pools = new[] { new { Name = "governed", CreationCapacity = 1, CurrentCapacity = capacity, ReviewAfterTicks = (long?)null, NextProviderGeneration = 0 } },
                Tickets = Array.Empty<int>(), Waiters = Array.Empty<int>(), ExpiredTickets = Array.Empty<int>(),
                ResizeOperations = Array.Empty<int>(), ConfirmationBindings = Array.Empty<int>(),
                ReleaseEvidence = Array.Empty<int>(), ReservationProvenance = Array.Empty<int>(), OwnershipConfirmations = Array.Empty<int>()
            };
            var payload = JsonSerializer.SerializeToUtf8Bytes(new { Kind = "state-committed", Operation = "pool-created", State = state });
            var record = ResourceGovernanceRecord.FromPersisted(1, ResourceGovernanceRecord.V1Format, payload, Hash(payload));
            // PR-017's permitted legacy form has no explicit version.
            return WorkflowRecord.Json(new { streams = new[] { new { partitionId = "managed", records = new[] { record } } } });
        }
        await Sql(db, $"""
            insert [{schema}].orcacore_provider_state values
                (N'workflow',1,2,@raw,sysdatetimeoffset()),
                (N'resource-pools',1,2,@pool,sysdatetimeoffset()),
                (N'resource-governance',1,2,@governance,sysdatetimeoffset());
            """, ("@raw", raw), ("@pool", pools), ("@governance", Accounting(1)));
        await using var connection = new SqlConnection(Connection(db));
        await connection.OpenAsync(Token);
        await using var tx = (SqlTransaction)await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, Token);
        var source = new OfflineStore(connection, tx, $"[{schema}].");
        await LegacyDocuments.ReadAsync(source, 100, Token);
        async Task Reject(string change, string value)
        {
            tx.Save("probe");
            await using var command = source.Command(change);
            command.Parameters.AddWithValue("@value", value);
            await command.ExecuteNonQueryAsync(Token);
            await Assert.ThrowsAsync<InvalidDataException>(() => LegacyDocuments.ReadAsync(source, 100, Token));
            tx.Rollback("probe");
        }
        const string assign = "update [conversion].orcacore_provider_state set payload_json=@value where state_key=";
        await Reject(assign + "N'resource-pools'", pools.Replace("\"currentCapacity\":2", "\"currentCapacity\":1", StringComparison.Ordinal));
        await Reject(assign + "N'resource-pools'", pools.Replace("\"nextProviderGeneration\":1", "\"nextProviderGeneration\":0", StringComparison.Ordinal));
        await Reject(assign + "N'resource-pools'", pools.Replace("\"tickets\":", "\"tickets\":[],\"tickets\":", StringComparison.Ordinal));
        await Reject(assign + "N'resource-governance'", Accounting(0));
        await Reject(assign + "N'resource-governance'", Accounting(1).Replace("\"records\":", "\"version\":2,\"records\":", StringComparison.Ordinal));
        await Reject("insert [conversion].orcacore_contract_bindings values(0x00,0x0102,@value)", "canonical");
        await Reject("""
            insert [conversion].orcacore_contract_bindings
            values(hashbytes('SHA2_256',N'definition/fixture'),convert(varbinary(max),N'definition/fixture'),@value)
            """, """{"plan":"x","digest":"changed","manifest":{}}""");
        await LegacyDocuments.ReadAsync(source, 100, Token);
    }
}
