namespace RaindropServer.Data.Migrations;

/// <summary>
/// Invites, kept by the hash of their code, and who joined with each.
/// </summary>
internal sealed class Migration0002Invites : SchemaMigration
{
    public override int Version => 2;

    public override string Name => "invites";

    public override IReadOnlyList<string> Statements(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Sqlite =>
        [
            """
            CREATE TABLE raindrop_invites (
                invite_id  TEXT    NOT NULL PRIMARY KEY,
                code_hash  TEXT    NOT NULL,
                created_by TEXT    NULL,
                created_at TEXT    NOT NULL,
                expires_at TEXT    NULL,
                max_uses   INTEGER NULL,
                uses       INTEGER NOT NULL,
                revoked_at TEXT    NULL
            )
            """,
            "CREATE UNIQUE INDEX ux_raindrop_invites_code ON raindrop_invites (code_hash)",
            """
            CREATE TABLE raindrop_invite_uses (
                invite_id TEXT NOT NULL,
                user_id   TEXT NOT NULL,
                used_at   TEXT NOT NULL,
                PRIMARY KEY (invite_id, user_id)
            )
            """
        ],
        SqlDialect.Postgres =>
        [
            """
            CREATE TABLE raindrop_invites (
                invite_id  varchar(36) NOT NULL PRIMARY KEY,
                code_hash  varchar(64) NOT NULL,
                created_by varchar(36) NULL,
                created_at timestamptz NOT NULL,
                expires_at timestamptz NULL,
                max_uses   integer     NULL,
                uses       integer     NOT NULL,
                revoked_at timestamptz NULL
            )
            """,
            "CREATE UNIQUE INDEX ux_raindrop_invites_code ON raindrop_invites (code_hash)",
            """
            CREATE TABLE raindrop_invite_uses (
                invite_id varchar(36) NOT NULL,
                user_id   varchar(36) NOT NULL,
                used_at   timestamptz NOT NULL,
                PRIMARY KEY (invite_id, user_id)
            )
            """
        ],
        SqlDialect.SqlServer =>
        [
            """
            CREATE TABLE raindrop_invites (
                invite_id  varchar(36) NOT NULL PRIMARY KEY,
                code_hash  varchar(64) NOT NULL,
                created_by varchar(36) NULL,
                created_at datetime2   NOT NULL,
                expires_at datetime2   NULL,
                max_uses   int         NULL,
                uses       int         NOT NULL,
                revoked_at datetime2   NULL
            )
            """,
            "CREATE UNIQUE INDEX ux_raindrop_invites_code ON raindrop_invites (code_hash)",
            """
            CREATE TABLE raindrop_invite_uses (
                invite_id varchar(36) NOT NULL,
                user_id   varchar(36) NOT NULL,
                used_at   datetime2   NOT NULL,
                PRIMARY KEY (invite_id, user_id)
            )
            """
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(dialect))
    };
}
