using Microsoft.Data.Sqlite;
using RaindropServer.Data;
using RaindropServer.Data.Migrations;
using RaindropServer.Data.Relational;
using RaindropServer.Data.Sqlite;
using RaindropServer.Members;
using RaindropServer.Users;

namespace RaindropServer.Tests;

/// <summary>
/// The schema migration runner. The made-up migrations here run on SQLite only, each test on a private
/// file: the PostgreSQL and SQL Server test databases are shared by the whole suite, and a made-up
/// version 1 in their ledger would stop the real version 1 from ever being applied there. The real
/// migrations run on every database under test through <see cref="TestDatabases.OpenAsync"/>.
/// </summary>
public class MigrationTests
{
    private sealed class TestMigration(int version, string name, params string[] statements) : SchemaMigration
    {
        public override int Version => version;
        public override string Name => name;
        public override IReadOnlyList<string> Statements(SqlDialect dialect) => statements;
    }

    private static readonly SchemaMigration CreateNotes = new TestMigration(
        1, "notes", "CREATE TABLE test_notes (note_id TEXT NOT NULL PRIMARY KEY, body TEXT NOT NULL)");

    private static readonly SchemaMigration AddPinned = new TestMigration(
        2, "notes_pinned", "ALTER TABLE test_notes ADD COLUMN pinned INTEGER NOT NULL DEFAULT 0");

    private static async Task<(SqliteDatabaseDriver Driver, DatabaseOptions Options)> BaselineAsync()
    {
        var driver = new SqliteDatabaseDriver();
        var options = new DatabaseOptions
        {
            Provider = "sqlite",
            ConnectionString = $"Data Source={Path.Combine(Path.GetTempPath(), $"raindrop-migrate-{Guid.NewGuid():N}.db")}"
        };
        await driver.EnsureSchemaAsync(options, default);
        return (driver, options);
    }

    private static async Task<List<string>> QueryAsync(DatabaseOptions options, string sql)
    {
        await using var connection = new SqliteConnection(options.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;

        var rows = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            rows.Add(Convert.ToString(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture)!);
        return rows;
    }

    [Fact]
    public async Task A_baseline_database_is_brought_up_to_date_once_and_a_second_run_changes_nothing()
    {
        var (driver, options) = await BaselineAsync();
        SchemaMigration[] migrations = [CreateNotes, AddPinned];

        var before = await driver.GetSchemaStatusAsync(options, migrations, default);
        Assert.Equal(0, before.CurrentVersion);
        Assert.Equal(2, before.LatestVersion);
        Assert.Equal([1, 2], before.Pending.Select(m => m.Version));

        var first = await driver.MigrateSchemaAsync(options, migrations, default);
        Assert.Equal(0, first.FromVersion);
        Assert.Equal(2, first.ToVersion);
        Assert.Equal([1, 2], first.Applied.Select(m => m.Version));

        // The second migration's column is there, so they ran in order.
        await QueryAsync(options, "INSERT INTO test_notes (note_id, body, pinned) VALUES ('a', 'hello', 1)");
        Assert.Equal(["1", "2"], await QueryAsync(options, "SELECT version FROM raindrop_schema_migrations ORDER BY version"));
        Assert.Equal(["notes", "notes_pinned"], await QueryAsync(options, "SELECT name FROM raindrop_schema_migrations ORDER BY version"));

        var second = await driver.MigrateSchemaAsync(options, migrations, default);
        Assert.Empty(second.Applied);
        Assert.Empty((await driver.GetSchemaStatusAsync(options, migrations, default)).Pending);
    }

    [Fact]
    public async Task A_later_build_applies_only_the_migrations_it_added()
    {
        var (driver, options) = await BaselineAsync();
        await driver.MigrateSchemaAsync(options, [CreateNotes], default);

        var result = await driver.MigrateSchemaAsync(options, [CreateNotes, AddPinned], default);

        Assert.Equal(1, result.FromVersion);
        Assert.Equal([2], result.Applied.Select(m => m.Version));
    }

    [Fact]
    public async Task A_database_a_newer_build_migrated_is_refused()
    {
        var (driver, options) = await BaselineAsync();
        await driver.MigrateSchemaAsync(options, [CreateNotes, AddPinned], default);

        var status = await driver.GetSchemaStatusAsync(options, [CreateNotes], default);
        Assert.True(status.IsNewerThanServer);

        await Assert.ThrowsAsync<SchemaVersionException>(() => driver.MigrateSchemaAsync(options, [CreateNotes], default));
        await Assert.ThrowsAsync<SchemaVersionException>(() => driver.MigrateSchemaAsync(options, [], default));
    }

    [Fact]
    public async Task A_failing_migration_is_rolled_back_and_leaves_the_ledger_where_it_was()
    {
        var (driver, options) = await BaselineAsync();
        var broken = new TestMigration(2, "broken",
            "CREATE TABLE test_half_done (id TEXT NOT NULL PRIMARY KEY)",
            "THIS IS NOT SQL");

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => driver.MigrateSchemaAsync(options, [CreateNotes, broken], default));

        Assert.Contains("0002_broken", failure.Message, StringComparison.Ordinal);
        Assert.Equal(["1"], await QueryAsync(options, "SELECT version FROM raindrop_schema_migrations"));
        Assert.Empty(await QueryAsync(options, "SELECT name FROM sqlite_master WHERE name = 'test_half_done'"));

        // Fixed in the next build, it applies.
        await driver.MigrateSchemaAsync(options, [CreateNotes, AddPinned], default);
        Assert.Equal(["1", "2"], await QueryAsync(options, "SELECT version FROM raindrop_schema_migrations ORDER BY version"));
    }

    [Fact]
    public void Migrations_must_be_numbered_one_two_three_with_no_gaps()
    {
        Assert.Throws<InvalidOperationException>(() => SchemaMigrations.Checked([AddPinned]));
        Assert.Throws<InvalidOperationException>(() => SchemaMigrations.Checked([CreateNotes, CreateNotes]));
        Assert.Throws<InvalidOperationException>(() => SchemaMigrations.Checked([new TestMigration(1, " ")]));
        SchemaMigrations.Checked(SchemaMigrations.All);
    }

    [Fact]
    public async Task The_printed_script_brings_the_database_to_the_same_version()
    {
        var (driver, options) = await BaselineAsync();
        await driver.MigrateSchemaAsync(options, [CreateNotes], default);
        var status = await driver.GetSchemaStatusAsync(options, [CreateNotes, AddPinned], default);

        var script = driver.MigrationScript(status);

        Assert.DoesNotContain("CREATE TABLE test_notes", script, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE test_notes ADD COLUMN pinned", script, StringComparison.Ordinal);
        await QueryAsync(options, script);
        Assert.Empty((await driver.GetSchemaStatusAsync(options, [CreateNotes, AddPinned], default)).Pending);
    }

    [Fact]
    public async Task Upgrading_removes_the_profiles_earlier_builds_left_behind_for_erased_accounts()
    {
        var (driver, options) = await BaselineAsync();
        await driver.MigrateSchemaAsync(options, SchemaMigrations.All.Where(m => m.Version < 13).ToList(), default);
        var users = driver.CreateUserStore(options);
        var profiles = driver.CreateMemberProfileStore(options);

        // Written through the stores, so the status is kept the way a running server keeps it.
        async Task<Guid> AccountWithProfileAsync(UserStatus status)
        {
            var id = Guid.NewGuid();
            var name = status == UserStatus.Erased ? null : id.ToString("N");
            await users.InsertAsync(new UserRecord
            {
                UserId = id,
                Username = name,
                UsernameNormalized = name,
                Status = status,
                CreatedAtUtc = DateTime.UtcNow
            }, default);
            await profiles.PutAsync(new MemberProfileRecord(id, [1, 2, 3], DateTime.UtcNow), default);
            return id;
        }

        var erased = await AccountWithProfileAsync(UserStatus.Erased);
        Guid[] kept =
        [
            await AccountWithProfileAsync(UserStatus.Active),
            await AccountWithProfileAsync(UserStatus.LeftDataPreserved),
            await AccountWithProfileAsync(UserStatus.Removed)
        ];

        await driver.MigrateSchemaAsync(options, default);

        var left = await profiles.FindAsync([erased, .. kept], default);
        Assert.Equal(kept.Order(), left.Select(profile => profile.UserId).Order());
    }

    [Fact]
    public async Task Every_table_a_migrated_database_holds_is_one_a_reset_drops()
    {
        var (driver, options) = await BaselineAsync();
        await driver.MigrateSchemaAsync(options, default);

        const string RaindropTables = "SELECT name FROM sqlite_master WHERE type = 'table' AND name LIKE 'raindrop\\_%' ESCAPE '\\'";
        var tables = await QueryAsync(options, RaindropTables);

        Assert.Contains(RelationalDatabaseDriver.MigrationLedgerTable, tables);
        Assert.Empty(tables.Except(RelationalDatabaseDriver.Tables));

        await driver.ResetSchemaAsync(options, default);
        Assert.Empty(await QueryAsync(options, RaindropTables));
    }
}
