using System.Data;
using System.Data.Common;
using System.Text;
using RaindropServer.Data.Migrations;

namespace RaindropServer.Data.Relational;

// The migration runner: the baseline schema comes from SchemaStatements, every change after it from
// the numbered migrations in SchemaMigrations.All, each applied once and recorded in the ledger.
public abstract partial class RelationalDatabaseDriver
{
    /// <summary>The table recording which migrations a database has applied.</summary>
    public const string MigrationLedgerTable = "raindrop_schema_migrations";

    /// <summary>Every table the schema owns — what <see cref="ResetSchemaAsync"/> drops.</summary>
    public static IReadOnlyList<string> Tables => TableNames;

    /// <summary>
    /// The dialect this driver speaks, which picks each migration's statements. The shipped drivers say
    /// which they are; a third-party driver that leaves it null must override
    /// <see cref="MigrationStatements"/> and <see cref="MigrationLedgerStatement"/> instead, or it cannot
    /// run migrations — and refuses to start once there are any.
    /// </summary>
    protected internal virtual SqlDialect? Dialect => null;

    /// <summary>The idempotent DDL creating <see cref="MigrationLedgerTable"/> in this dialect.</summary>
    protected internal virtual string MigrationLedgerStatement => RequireDialect() switch
    {
        SqlDialect.Sqlite => $"""
            CREATE TABLE IF NOT EXISTS {MigrationLedgerTable} (
                version    INTEGER NOT NULL PRIMARY KEY,
                name       TEXT    NOT NULL,
                applied_at TEXT    NOT NULL
            )
            """,
        SqlDialect.Postgres => $"""
            CREATE TABLE IF NOT EXISTS {MigrationLedgerTable} (
                version    integer      NOT NULL PRIMARY KEY,
                name       varchar(200) NOT NULL,
                applied_at timestamptz  NOT NULL
            )
            """,
        SqlDialect.SqlServer => $"""
            IF OBJECT_ID(N'{MigrationLedgerTable}', N'U') IS NULL
            CREATE TABLE {MigrationLedgerTable} (
                version    int          NOT NULL PRIMARY KEY,
                name       varchar(200) NOT NULL,
                applied_at datetime2    NOT NULL
            )
            """,
        _ => throw new NotSupportedException()
    };

    /// <summary>The statements <paramref name="migration"/> runs on this database.</summary>
    protected internal virtual IReadOnlyList<string> MigrationStatements(SchemaMigration migration) =>
        migration.Statements(RequireDialect());

    /// <inheritdoc />
    public Task<SchemaStatus> GetSchemaStatusAsync(DatabaseOptions options, CancellationToken cancellationToken) =>
        GetSchemaStatusAsync(options, SchemaMigrations.All, cancellationToken);

    /// <summary>Where the database stands against <paramref name="migrations"/>, changing nothing.</summary>
    public async Task<SchemaStatus> GetSchemaStatusAsync(
        DatabaseOptions options, IReadOnlyList<SchemaMigration> migrations, CancellationToken cancellationToken)
    {
        await using var connection = await OpenMigrationConnectionAsync(options, cancellationToken);
        var applied = await ReadAppliedOrNoneAsync(connection, cancellationToken);
        return StatusOf(applied, migrations);
    }

    /// <inheritdoc />
    public Task<SchemaMigrationResult> MigrateSchemaAsync(DatabaseOptions options, CancellationToken cancellationToken) =>
        MigrateSchemaAsync(options, SchemaMigrations.All, cancellationToken);

    /// <summary>
    /// Applies every migration in <paramref name="migrations"/> the database has not applied yet, oldest
    /// first, each in one transaction with its ledger row (unless it says it cannot be).
    /// </summary>
    /// <exception cref="SchemaVersionException">The database was migrated by a newer build.</exception>
    public async Task<SchemaMigrationResult> MigrateSchemaAsync(
        DatabaseOptions options, IReadOnlyList<SchemaMigration> migrations, CancellationToken cancellationToken)
    {
        SchemaMigrations.Checked(migrations);

        await using var connection = await OpenMigrationConnectionAsync(options, cancellationToken);

        if (Dialect is null && migrations.Count == 0)
        {
            // Nothing to apply, so a driver that cannot run migrations is not asked to; but a database a
            // newer build migrated is still refused, if it has a ledger to say so.
            var existing = await ReadAppliedOrNoneAsync(connection, cancellationToken);
            var none = StatusOf(existing, migrations);
            return none.IsNewerThanServer ? throw NewerThanServer(none) : SchemaMigrationResult.None;
        }

        // The ledger exists from the first start of a build that has the runner, whether or not there
        // is anything to apply yet, so every later build finds it.
        await ExecuteAsync(connection, null, MigrationLedgerStatement, cancellationToken);

        var applied = await ReadAppliedAsync(connection, null, cancellationToken);
        var status = StatusOf(applied, migrations);
        if (status.IsNewerThanServer)
            throw NewerThanServer(status);

        var done = new List<SchemaMigration>();
        foreach (var migration in status.Pending)
        {
            if (await ApplyAsync(connection, migration, cancellationToken))
                done.Add(migration);
        }

        return new SchemaMigrationResult(status.CurrentVersion, status.LatestVersion, done);
    }

    /// <summary>
    /// The SQL that would bring a database at <paramref name="status"/> up to date, ledger rows included —
    /// for an owner whose database is changed by somebody else (<see cref="DatabaseOptions.AutoCreateSchema"/>
    /// off). Statements end with a semicolon; transactional migrations are wrapped in a transaction.
    /// </summary>
    public string MigrationScript(SchemaStatus status)
    {
        var script = new StringBuilder();
        script.AppendLine($"-- Raindrop schema migrations for the '{Name}' database module.");
        script.AppendLine($"-- From version {status.CurrentVersion} to {status.LatestVersion}.");
        script.AppendLine();
        script.AppendLine($"{MigrationLedgerStatement.TrimEnd()};");

        foreach (var migration in status.Pending)
        {
            script.AppendLine();
            script.AppendLine($"-- {migration}");
            if (migration.Transactional)
                script.AppendLine("BEGIN TRANSACTION;");

            foreach (var statement in MigrationStatements(migration))
                script.AppendLine($"{statement.TrimEnd()};");

            var name = migration.Name.Replace("'", "''", StringComparison.Ordinal);
            script.AppendLine(
                $"INSERT INTO {MigrationLedgerTable} (version, name, applied_at) " +
                $"VALUES ({migration.Version}, '{name}', {UtcNowSql});");

            if (migration.Transactional)
                script.AppendLine("COMMIT;");
        }

        return script.ToString();
    }

    private string UtcNowSql => Dialect switch
    {
        SqlDialect.SqlServer => "SYSUTCDATETIME()",
        _ => "CURRENT_TIMESTAMP"
    };

    /// <summary>Applies one migration; false when another server applied it first.</summary>
    private async Task<bool> ApplyAsync(DbConnection connection, SchemaMigration migration, CancellationToken cancellationToken)
    {
        var statements = MigrationStatements(migration);

        if (!migration.Transactional)
        {
            foreach (var statement in statements)
                await ExecuteAsync(connection, null, statement, cancellationToken);

            if (await TryRecordAsync(connection, null, migration, cancellationToken))
                return true;

            return await AppliedByAnotherAsync(connection, migration, cancellationToken)
                ? false
                : throw new InvalidOperationException($"Could not record schema migration {migration} in {MigrationLedgerTable}.");
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            // The ledger row goes first. Its primary key is what stops two servers starting on one
            // database from both applying a migration: the second insert waits for the first
            // transaction, then fails, before it has run any of the migration's statements.
            if (!await TryRecordAsync(connection, transaction, migration, cancellationToken))
            {
                await transaction.RollbackAsync(CancellationToken.None);
                return await AppliedByAnotherAsync(connection, migration, cancellationToken)
                    ? false
                    : throw new InvalidOperationException($"Could not record schema migration {migration} in {MigrationLedgerTable}.");
            }

            foreach (var statement in statements)
                await ExecuteAsync(connection, transaction, statement, cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            throw new InvalidOperationException(
                $"Schema migration {migration} failed and was rolled back; the database is still at the version " +
                $"before it. {ex.Message}", ex);
        }
    }

    private async Task<bool> TryRecordAsync(
        DbConnection connection, DbTransaction? transaction, SchemaMigration migration, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText =
            $"INSERT INTO {MigrationLedgerTable} (version, name, applied_at) VALUES (@version, @name, @applied_at)";

        Add(command, "@version", migration.Version);
        Add(command, "@name", migration.Name);
        var appliedAt = command.CreateParameter();
        appliedAt.ParameterName = "@applied_at";
        BindTimestamp(appliedAt, DateTime.UtcNow);
        command.Parameters.Add(appliedAt);

        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
            return true;
        }
        catch (DbException)
        {
            return false;
        }
    }

    private static async Task<bool> AppliedByAnotherAsync(
        DbConnection connection, SchemaMigration migration, CancellationToken cancellationToken) =>
        (await ReadAppliedAsync(connection, null, cancellationToken)).Contains(migration.Version);

    private static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    private async Task<DbConnection> OpenMigrationConnectionAsync(DatabaseOptions options, CancellationToken cancellationToken)
    {
        var connection = CreateConnection(options.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task ExecuteAsync(
        DbConnection connection, DbTransaction? transaction, string sql, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.CommandType = CommandType.Text;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>The versions applied, or none when the database has no ledger yet.</summary>
    private static async Task<IReadOnlySet<int>> ReadAppliedOrNoneAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        try
        {
            return await ReadAppliedAsync(connection, null, cancellationToken);
        }
        catch (DbException)
        {
            // The connection opened, so the query failing means the ledger is not there: a database
            // that has only ever had the baseline.
            return new HashSet<int>();
        }
    }

    private static async Task<IReadOnlySet<int>> ReadAppliedAsync(
        DbConnection connection, DbTransaction? transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT version FROM {MigrationLedgerTable}";

        var versions = new HashSet<int>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            versions.Add(Convert.ToInt32(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture));

        return versions;
    }

    private static SchemaStatus StatusOf(IReadOnlySet<int> applied, IReadOnlyList<SchemaMigration> migrations)
    {
        var current = applied.Count == 0 ? 0 : applied.Max();
        var latest = migrations.Count == 0 ? 0 : migrations[^1].Version;
        var pending = migrations.Where(migration => !applied.Contains(migration.Version)).ToList();
        return new SchemaStatus(current, latest, pending);
    }

    private static SchemaVersionException NewerThanServer(SchemaStatus status) => new(
        $"The database is at schema version {status.CurrentVersion}, but this build of Raindrop only knows up to " +
        $"version {status.LatestVersion}: a newer build has already upgraded it. Run that build (or newer), or " +
        "restore a backup taken before the upgrade.");

    private SqlDialect RequireDialect() => Dialect ?? throw new NotSupportedException(
        $"The '{Name}' database driver does not say which SQL dialect it speaks, so it cannot run schema " +
        "migrations. Override Dialect, or MigrationStatements and MigrationLedgerStatement.");
}
