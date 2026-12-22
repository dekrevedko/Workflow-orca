using System.Data;
using Microsoft.Data.SqlClient;
using OrcaCore.Abstractions.Providers;

namespace OrcaCore.Providers.SqlServer.Internal;

internal sealed partial class SqlServerSchema(string connectionString, string schema)
{
    private const int ApplicationLockTimeoutMilliseconds = 5_000;
    private const int ApplicationLockResourceMaxLength = 255;
    private const int MigrationCommandTimeoutSeconds = 120;
    private const int SqlServerIdentifierMaxLength = 128;
    internal const string BootstrapLock = "orcacore:migrations:bootstrap";
    private readonly string quotedSchema = QuoteSchema(schema);

    internal Task<Guid> InitializeAsync(CancellationToken cancellationToken) =>
        InitializeAsync(null, null, cancellationToken);

    internal Task CreateImportAsync(Guid source, byte[] sourceDigest, CancellationToken cancellationToken)
    {
        if (source == Guid.Empty || sourceDigest is not { Length: 32 })
            throw new ArgumentException("Missing conversion source identity.");
        return InitializeAsync(source, sourceDigest.ToArray(), cancellationToken);
    }

    private async Task<Guid> InitializeAsync(Guid? source, byte[]? sourceDigest, CancellationToken token)
    {
        var migration = EmbeddedSqlServerMigrations.Load().Single();
        if (migration.Id != "001_initial" || migration.ContentDigest != SqlServerActivation.JournalDigest)
            throw new InvalidOperationException("Unrecognized SQL Server first-create script.");

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(token).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandTimeout = MigrationCommandTimeoutSeconds;
        command.Parameters.Add("@schema", SqlDbType.NVarChar, SqlServerIdentifierMaxLength).Value = schema;
        command.Parameters.Add("@marker", SqlDbType.NVarChar, 512).Value = quotedSchema + ".orcacore_activation";
        // This autocommit hint can only rule out provisioning. A marker is never proof of readiness.
        // Avoid holding catalog locks while waiting for another initializer to complete its DDL.
        command.CommandText = "select object_id(@marker, N'U')";
        var provisioned = await command.ExecuteScalarAsync(token).ConfigureAwait(false) is int;

        await using var transaction = (SqlTransaction)await connection
            .BeginTransactionAsync(IsolationLevel.Serializable, token).ConfigureAwait(false);
        command.Transaction = transaction;
        var disposition = 2;
        if (!provisioned)
        {
            // SQL schema aliases are collation-dependent, while sp_getapplock compares binary names.
            // Serialize only first creation at database scope, then re-evaluate under this lock.
            await AcquireTransactionLockAsync(connection, transaction, BootstrapLock, token).ConfigureAwait(false);
            // An externally reserved empty namespace is valid only with full visibility of its objects.
            command.CommandText = """
                declare @id int=schema_id(@schema);
                select case when @id is null then 0
                            when has_perms_by_name(quotename(@schema),'SCHEMA','VIEW DEFINITION')=1
                                 and not exists (select 1 from sys.objects where schema_id=@id) then 1
                            else 2 end
                """;
            disposition = (int)(await command.ExecuteScalarAsync(token).ConfigureAwait(false))!;
        }
        var fresh = disposition is 0 or 1;
        if (fresh)
        {
            if (disposition == 0)
                await ExecuteAsync(connection, transaction, $"create schema {quotedSchema}", token).ConfigureAwait(false);
            await ExecuteAsync(connection, transaction, $"""
                create table {quotedSchema}.[orcacore_migrations] (
                    [migration_id] nvarchar(200) not null,
                    [content_digest] char(64) not null,
                    [applied_at] datetimeoffset(7) not null,
                    constraint [pk_orcacore_migrations] primary key ([migration_id])
                );
                """, token).ConfigureAwait(false);
            // CREATE FUNCTION requires its own batch. Split trusted source before inserting any identifier.
            command.CommandText = "select schema_name(schema_id(@schema))";
            var physicalName = QuoteSchema((string)(await command.ExecuteScalarAsync(token).ConfigureAwait(false))!);
            foreach (var batch in migration.Sql.Split("\nGO\n", StringSplitOptions.RemoveEmptyEntries))
                await ExecuteAsync(connection, transaction,
                    batch.Replace("{{schema}}", physicalName, StringComparison.Ordinal), token).ConfigureAwait(false);
            command.CommandText = $"""
                insert into {quotedSchema}.orcacore_migrations values (N'001_initial', @digest, sysdatetimeoffset())
                """;
            command.Parameters.Add("@digest", SqlDbType.Char, 64).Value = migration.ContentDigest;
            await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        }
        else
        {
            if (source.HasValue) throw new InvalidOperationException("Conversion requires a new target schema.");
            command.CommandText = $"""
                select content_digest from {quotedSchema}.orcacore_migrations with (holdlock)
                where migration_id=N'001_initial'
                """;
            if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) as string != migration.ContentDigest)
                throw new InvalidOperationException(
                    $"Applied SQL Server migration '{migration.Id}' has a different content digest.");
        }

        await VerifyShapeAsync(connection, transaction, schema, token).ConfigureAwait(false);
        if (fresh)
        {
            command.CommandText = $"""
                insert into {quotedSchema}.orcacore_activation
                    (singleton, incarnation, target_object, target_schema, target_database, journal_digest,
                     shape_digest, source_incarnation, source_digest, reconciliation_digest, seal)
                select 1, a.*, case when @source is null then {ActivationSeal} end
                from (
                    select incarnation, object_id(@marker, N'U') as target_object, schema_name(schema_id(@schema)) as target_schema,
                           db_name() as target_database, 0x{SqlServerActivation.JournalDigest} as journal_digest,
                           0x{SqlServerActivation.ShapeDigest} as shape_digest, @source as source_incarnation, @snapshot as source_digest,
                           cast(null as binary(32)) as reconciliation_digest
                    from {quotedSchema}.orcacore_execution_store where singleton=1 and protocol=2
                ) a
                """;
            command.Parameters.Add("@source", SqlDbType.UniqueIdentifier).Value = (object?)source ?? DBNull.Value;
            command.Parameters.Add("@snapshot", SqlDbType.Binary, 32).Value = (object?)sourceDigest ?? DBNull.Value;
            if (await command.ExecuteNonQueryAsync(token).ConfigureAwait(false) != 1)
                throw new InvalidOperationException("Failed to initialize SQL Server activation.");
        }

        command.CommandText = $"""
            if not exists (select 1 from {quotedSchema}.orcacore_acceptance where singleton=1 and high_water>=0)
                throw 51000, 'Missing SQL Server acceptance counter.', 1;
            """;
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        // An unsealed import has no active incarnation to publish to a host.
        var incarnation = source.HasValue ? Guid.Empty
            : await SqlServerActivation.RequireAsync(connection, transaction, quotedSchema + ".", token).ConfigureAwait(false);
        await transaction.CommitAsync(token).ConfigureAwait(false);
        return incarnation;
    }

    internal const string ActivationSeal = SqlServerActivation.Seal;

    // Bind ordered catalog structure independently of user data, schema names, generated
    // constraint names, current sequence positions and physical object IDs. The pinned digest
    // comes from a clean SQL Server 2022 installation. P03 also compares a separate inventory.
    internal static Task VerifyShapeAsync(SqlConnection connection, SqlTransaction transaction,
        string schemaName, CancellationToken token) =>
        CheckShapeAsync(connection, transaction, schemaName, SqlServerActivation.ShapeDigest, token);

    private static async Task CheckShapeAsync(SqlConnection connection, SqlTransaction transaction,
        string schemaName, string expectedDigest, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandTimeout = MigrationCommandTimeoutSeconds;
        command.Parameters.Add("@name", SqlDbType.NVarChar, SqlServerIdentifierMaxLength).Value = schemaName;
        command.CommandText = $"""
            declare @id int=schema_id(@name);
            if not exists (select 1 from sys.schemas where schema_id=@id)
                or exists (select 1 from sys.security_predicates p join sys.tables t
                           on t.object_id=p.target_object_id where t.schema_id=@id)
                throw 51000, 'Missing or filtered SQL Server workflow schema.', 1;
            declare @prefix nvarchar(260)=quotename(schema_name(@id))+N'.';
            declare @actual binary(32) = hashbytes('SHA2_256', (
                select
                    (select t.name,t.temporal_type,t.is_memory_optimized,t.is_filetable
                     from sys.tables t where t.schema_id=@id
                     order by t.name collate Latin1_General_100_BIN2 for json path) as tables,
                    (select t.name as tbl,c.column_id,c.name,ty.name as typ,c.max_length,c.precision,c.scale,c.is_nullable,
                            case when t.name like 'dag[_]%' or c.name in
                                     ('family','key_text','lane','writer_key','destination','event_type','event_name','correlation')
                                 then c.collation_name
                                 when c.collation_name=convert(nvarchar(128),databasepropertyex(db_name(),'Collation'))
                                 then N'default' else c.collation_name end as collation_name,
                            c.is_hidden,c.is_masked,c.is_sparse,c.generated_always_type,c.encryption_type,
                            dc.definition as default_expr,cc.definition as computed_expr,cc.is_persisted,
                            convert(bigint,i.seed_value) as seed,convert(bigint,i.increment_value) as increment
                     from sys.tables t join sys.columns c on c.object_id=t.object_id
                     join sys.types ty on ty.user_type_id=c.user_type_id
                     left join sys.default_constraints dc on dc.object_id=c.default_object_id
                     left join sys.computed_columns cc on cc.object_id=t.object_id and cc.column_id=c.column_id
                     left join sys.identity_columns i on i.object_id=t.object_id and i.column_id=c.column_id
                     where t.schema_id=@id order by t.name collate Latin1_General_100_BIN2,c.column_id for json path) as columns,
                    (select t.name as tbl,case when k.is_system_named=1 then null else i.name end as name,
                            i.type,i.is_primary_key,i.is_unique,i.is_unique_constraint,i.is_disabled,i.is_hypothetical,
                            i.ignore_dup_key,i.filter_definition,
                            (select c.name,ic.key_ordinal,ic.is_descending_key,ic.is_included_column
                             from sys.index_columns ic join sys.columns c on c.object_id=ic.object_id and c.column_id=ic.column_id
                             where ic.object_id=t.object_id and ic.index_id=i.index_id
                             order by ic.index_column_id for json path) as members
                     from sys.tables t join sys.indexes i on i.object_id=t.object_id
                     left join sys.key_constraints k on k.parent_object_id=t.object_id and k.unique_index_id=i.index_id
                     where t.schema_id=@id order by t.name collate Latin1_General_100_BIN2,i.index_id for json path) as indexes,
                    (select t.name as tbl,case when c.is_system_named=1 then null else c.name end as name,c.parent_column_id,
                            replace(c.definition collate Latin1_General_100_BIN2,@prefix,N'[namespace].') as definition,
                            c.is_disabled,c.is_not_trusted,c.is_not_for_replication
                     from sys.tables t join sys.check_constraints c on c.parent_object_id=t.object_id
                     where t.schema_id=@id order by t.name collate Latin1_General_100_BIN2,c.parent_column_id,
                            replace(c.definition collate Latin1_General_100_BIN2,@prefix,N'[namespace].') for json path) as checks,
                    (select o.name,m.is_schema_bound,m.uses_ansi_nulls,m.uses_quoted_identifier,
                            replace(m.definition collate Latin1_General_100_BIN2,@prefix,N'[namespace].') as definition
                     from sys.objects o join sys.sql_modules m on m.object_id=o.object_id
                     where o.schema_id=@id and o.type='FN'
                     order by o.name collate Latin1_General_100_BIN2 for json path) as functions,
                    (select t.name as tbl,case when f.is_system_named=1 then null else f.name end as name,
                            f.is_disabled,f.is_not_trusted,f.is_not_for_replication,f.delete_referential_action,f.update_referential_action,
                            fc.constraint_column_id,fc.parent_column_id,rt.name as ref_table,fc.referenced_column_id,
                            case when rt.schema_id=@id and t.schema_id=@id then 1 else 0 end as local_key
                     from sys.foreign_keys f join sys.foreign_key_columns fc on fc.constraint_object_id=f.object_id
                     join sys.tables t on t.object_id=f.parent_object_id join sys.tables rt on rt.object_id=f.referenced_object_id
                     where t.schema_id=@id or rt.schema_id=@id order by t.name collate Latin1_General_100_BIN2,
                            fc.constraint_column_id for json path) as foreign_keys,
                    (select s.name,s.system_type_id,convert(bigint,s.start_value) as initial,convert(bigint,s.increment) as increment,
                            convert(bigint,s.minimum_value) as minimum,convert(bigint,s.maximum_value) as maximum,
                            s.is_cycling,s.is_cached,s.cache_size
                     from sys.sequences s where s.schema_id=@id order by s.name collate Latin1_General_100_BIN2 for json path) as sequences
                for json path,without_array_wrapper
            ));
            if @actual is null or @actual<>0x{expectedDigest}
                throw 51000, 'Incompatible SQL Server workflow schema.', 1;
            """;
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    internal static async Task AcquireTransactionLockAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string resource,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            declare @result int;
            exec @result = sys.sp_getapplock
                @Resource = @resource,
                @LockMode = N'Exclusive',
                @LockOwner = N'Transaction',
                @LockTimeout = @lockTimeout;
            select @result;
            """;
        command.Parameters.Add(new SqlParameter("@resource", SqlDbType.NVarChar, ApplicationLockResourceMaxLength) { Value = resource });
        command.Parameters.Add(new SqlParameter("@lockTimeout", SqlDbType.Int) { Value = ApplicationLockTimeoutMilliseconds });
        var result = Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            System.Globalization.CultureInfo.InvariantCulture);
        if (result < 0)
        {
            throw new InvalidOperationException(
                $"SQL Server application lock '{resource}' could not be acquired (result {result}).");
        }
    }

    internal static string QuoteSchema(string schema)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        if (schema.Length > SqlServerIdentifierMaxLength)
        {
            throw new ArgumentOutOfRangeException(
                nameof(schema),
                schema,
                $"A SQL Server schema name cannot exceed {SqlServerIdentifierMaxLength} characters.");
        }

        using var builder = new SqlCommandBuilder();
        return builder.QuoteIdentifier(schema);
    }

    private static async Task ExecuteAsync(
        SqlConnection connection,
        SqlTransaction transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandTimeout = MigrationCommandTimeoutSeconds;
        _ = await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
