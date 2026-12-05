namespace RaindropServer.Data.Migrations;

/// <summary>The SQL dialects the shipped database modules speak, so one migration can say how each spells it.</summary>
public enum SqlDialect
{
    Sqlite,
    Postgres,
    SqlServer
}

/// <summary>
/// One numbered change to the schema, applied once per database and recorded in
/// <c>raindrop_schema_migrations</c>. The schema <see cref="IDatabaseDriver.EnsureSchemaAsync"/> creates is
/// the frozen baseline; every change after it — a new table, a new column, a changed index — is a
/// migration, so a deployed database is brought up to date by the server itself rather than by hand.
/// </summary>
/// <remarks>
/// A migration is never edited once released, and never renumbered: a database that already applied
/// version 3 will not look at version 3 again. Fix a released mistake with a new migration. Add new
/// ones to <see cref="SchemaMigrations.All"/>, numbered one after the last.
/// </remarks>
public abstract class SchemaMigration
{
    /// <summary>The migration's number: unique, and one after the previous migration's.</summary>
    public abstract int Version { get; }

    /// <summary>A short snake_case description, recorded beside the version, e.g. <c>server_bans</c>.</summary>
    public abstract string Name { get; }

    /// <summary>
    /// Whether the statements run inside one transaction with the ledger row. True for everything the
    /// three databases can roll back; a migration whose statements cannot run in a transaction (for
    /// example PostgreSQL's <c>CREATE INDEX CONCURRENTLY</c>) says false and must then be safe to run
    /// again after a crash part way through.
    /// </summary>
    public virtual bool Transactional => true;

    /// <summary>The statements for <paramref name="dialect"/>, run in order.</summary>
    public abstract IReadOnlyList<string> Statements(SqlDialect dialect);

    public override string ToString() => $"{Version:D4}_{Name}";
}

/// <summary>Where a database stands against the migrations this build knows.</summary>
/// <param name="CurrentVersion">The highest version the database has applied; 0 for the baseline alone.</param>
/// <param name="LatestVersion">The highest version this build knows.</param>
/// <param name="Pending">The migrations not yet applied, in the order they will run.</param>
public sealed record SchemaStatus(int CurrentVersion, int LatestVersion, IReadOnlyList<SchemaMigration> Pending)
{
    /// <summary>The answer of a driver that has no migrations to run.</summary>
    public static SchemaStatus Unversioned { get; } = new(0, 0, []);

    /// <summary>True when the database was migrated by a newer build than this one.</summary>
    public bool IsNewerThanServer => CurrentVersion > LatestVersion;
}

/// <summary>What a migration run did.</summary>
/// <param name="FromVersion">The version the database was at before.</param>
/// <param name="ToVersion">The version it is at now.</param>
/// <param name="Applied">The migrations this run applied, in order; empty when it was already current.</param>
public sealed record SchemaMigrationResult(int FromVersion, int ToVersion, IReadOnlyList<SchemaMigration> Applied)
{
    /// <summary>The answer of a driver that has no migrations to run.</summary>
    public static SchemaMigrationResult None { get; } = new(0, 0, []);
}

/// <summary>
/// A database whose schema this build cannot use as it is: migrated by a newer build, or with
/// migrations pending while the server is not allowed to change the schema itself.
/// </summary>
public sealed class SchemaVersionException(string message) : InvalidOperationException(message);
