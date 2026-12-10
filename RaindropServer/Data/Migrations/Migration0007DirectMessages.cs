namespace RaindropServer.Data.Migrations;

/// <summary>
/// Direct messages: a direct channel's two members on the channel row, and who has blocked whom.
/// </summary>
internal sealed class Migration0007DirectMessages : SchemaMigration
{
    public override int Version => 7;

    public override string Name => "direct_messages";

    public override IReadOnlyList<string> Statements(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Sqlite =>
        [
            "ALTER TABLE raindrop_channels ADD COLUMN direct_a TEXT NULL",
            "ALTER TABLE raindrop_channels ADD COLUMN direct_b TEXT NULL",
            """
            CREATE TABLE raindrop_member_blocks (
                blocker_id TEXT NOT NULL,
                blocked_id TEXT NOT NULL,
                created_at TEXT NOT NULL,
                PRIMARY KEY (blocker_id, blocked_id)
            )
            """
        ],
        SqlDialect.Postgres =>
        [
            "ALTER TABLE raindrop_channels ADD COLUMN direct_a varchar(36) NULL",
            "ALTER TABLE raindrop_channels ADD COLUMN direct_b varchar(36) NULL",
            """
            CREATE TABLE raindrop_member_blocks (
                blocker_id varchar(36) NOT NULL,
                blocked_id varchar(36) NOT NULL,
                created_at timestamptz NOT NULL,
                PRIMARY KEY (blocker_id, blocked_id)
            )
            """
        ],
        SqlDialect.SqlServer =>
        [
            "ALTER TABLE raindrop_channels ADD direct_a varchar(36) NULL",
            "ALTER TABLE raindrop_channels ADD direct_b varchar(36) NULL",
            """
            CREATE TABLE raindrop_member_blocks (
                blocker_id varchar(36) NOT NULL,
                blocked_id varchar(36) NOT NULL,
                created_at datetime2 NOT NULL,
                PRIMARY KEY (blocker_id, blocked_id)
            )
            """
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(dialect))
    };
}
