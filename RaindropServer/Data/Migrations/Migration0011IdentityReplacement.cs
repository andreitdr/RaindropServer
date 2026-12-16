namespace RaindropServer.Data.Migrations;

/// <summary>
/// Replacing an identity with the recovery words: each account's recovery authority, the authenticators it
/// recently changed (a null secret means it had none), and when and why an identity key last took another's
/// place. Identities reset before this build have no date, and read as never reset.
/// </summary>
internal sealed class Migration0011IdentityReplacement : SchemaMigration
{
    public override int Version => 11;

    public override string Name => "identity_replacement";

    public override IReadOnlyList<string> Statements(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Sqlite =>
        [
            """
            CREATE TABLE raindrop_recovery_authorities (
                user_id    TEXT NOT NULL PRIMARY KEY,
                lookup_id  TEXT NOT NULL,
                public_key BLOB NOT NULL,
                sealed_key BLOB NOT NULL,
                created_at TEXT NOT NULL
            )
            """,
            "CREATE UNIQUE INDEX ux_raindrop_recovery_authorities_lookup ON raindrop_recovery_authorities (lookup_id)",
            """
            CREATE TABLE raindrop_displaced_authenticators (
                entry_id     TEXT NOT NULL PRIMARY KEY,
                user_id      TEXT NOT NULL,
                secret       BLOB NULL,
                backup_codes TEXT NOT NULL,
                last_step    INTEGER NOT NULL,
                created_at   TEXT NOT NULL,
                displaced_at TEXT NOT NULL
            )
            """,
            "CREATE INDEX ix_raindrop_displaced_authenticators_user ON raindrop_displaced_authenticators (user_id, displaced_at)",
            "ALTER TABLE raindrop_user_identities ADD COLUMN reset_at TEXT NULL",
            "ALTER TABLE raindrop_user_identities ADD COLUMN reset_reason INTEGER NOT NULL DEFAULT 0"
        ],
        SqlDialect.Postgres =>
        [
            """
            CREATE TABLE raindrop_recovery_authorities (
                user_id    varchar(36) NOT NULL PRIMARY KEY,
                lookup_id  varchar(32) NOT NULL,
                public_key bytea NOT NULL,
                sealed_key bytea NOT NULL,
                created_at timestamptz NOT NULL
            )
            """,
            "CREATE UNIQUE INDEX ux_raindrop_recovery_authorities_lookup ON raindrop_recovery_authorities (lookup_id)",
            """
            CREATE TABLE raindrop_displaced_authenticators (
                entry_id     varchar(36) NOT NULL PRIMARY KEY,
                user_id      varchar(36) NOT NULL,
                secret       bytea NULL,
                backup_codes text NOT NULL,
                last_step    bigint NOT NULL,
                created_at   timestamptz NOT NULL,
                displaced_at timestamptz NOT NULL
            )
            """,
            "CREATE INDEX ix_raindrop_displaced_authenticators_user ON raindrop_displaced_authenticators (user_id, displaced_at)",
            "ALTER TABLE raindrop_user_identities ADD COLUMN reset_at timestamptz NULL",
            "ALTER TABLE raindrop_user_identities ADD COLUMN reset_reason integer NOT NULL DEFAULT 0"
        ],
        SqlDialect.SqlServer =>
        [
            """
            CREATE TABLE raindrop_recovery_authorities (
                user_id    varchar(36) NOT NULL PRIMARY KEY,
                lookup_id  varchar(32) NOT NULL,
                public_key varbinary(32) NOT NULL,
                sealed_key varbinary(256) NOT NULL,
                created_at datetime2 NOT NULL
            )
            """,
            "CREATE UNIQUE INDEX ux_raindrop_recovery_authorities_lookup ON raindrop_recovery_authorities (lookup_id)",
            """
            CREATE TABLE raindrop_displaced_authenticators (
                entry_id     varchar(36) NOT NULL PRIMARY KEY,
                user_id      varchar(36) NOT NULL,
                secret       varbinary(64) NULL,
                backup_codes varchar(max) NOT NULL,
                last_step    bigint NOT NULL,
                created_at   datetime2 NOT NULL,
                displaced_at datetime2 NOT NULL
            )
            """,
            "CREATE INDEX ix_raindrop_displaced_authenticators_user ON raindrop_displaced_authenticators (user_id, displaced_at)",
            "ALTER TABLE raindrop_user_identities ADD reset_at datetime2 NULL",
            "ALTER TABLE raindrop_user_identities ADD reset_reason int NOT NULL CONSTRAINT df_raindrop_user_identities_reset_reason DEFAULT 0"
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(dialect))
    };
}
