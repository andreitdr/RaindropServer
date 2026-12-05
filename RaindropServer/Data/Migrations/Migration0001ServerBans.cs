namespace RaindropServer.Data.Migrations;

/// <summary>
/// The server's ban list: one row per removed member, kicked until a time or banned until lifted.
/// </summary>
internal sealed class Migration0001ServerBans : SchemaMigration
{
    public override int Version => 1;

    public override string Name => "server_bans";

    public override IReadOnlyList<string> Statements(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Sqlite =>
        [
            """
            CREATE TABLE raindrop_server_bans (
                user_id    TEXT    NOT NULL PRIMARY KEY,
                kind       INTEGER NOT NULL,
                until_at   TEXT    NULL,
                reason     TEXT    NULL,
                removed_by TEXT    NULL,
                removed_at TEXT    NOT NULL
            )
            """
        ],
        SqlDialect.Postgres =>
        [
            """
            CREATE TABLE raindrop_server_bans (
                user_id    varchar(36)  NOT NULL PRIMARY KEY,
                kind       integer      NOT NULL,
                until_at   timestamptz  NULL,
                reason     varchar(500) NULL,
                removed_by varchar(36)  NULL,
                removed_at timestamptz  NOT NULL
            )
            """
        ],
        SqlDialect.SqlServer =>
        [
            """
            CREATE TABLE raindrop_server_bans (
                user_id    varchar(36)   NOT NULL PRIMARY KEY,
                kind       int           NOT NULL,
                until_at   datetime2     NULL,
                reason     nvarchar(500) NULL,
                removed_by varchar(36)   NULL,
                removed_at datetime2     NOT NULL
            )
            """
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(dialect))
    };
}
