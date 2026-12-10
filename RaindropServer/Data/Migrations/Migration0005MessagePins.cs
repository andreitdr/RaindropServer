namespace RaindropServer.Data.Migrations;

/// <summary>Messages pinned to their channel.</summary>
internal sealed class Migration0005MessagePins : SchemaMigration
{
    public override int Version => 5;

    public override string Name => "message_pins";

    public override IReadOnlyList<string> Statements(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Sqlite =>
        [
            """
            CREATE TABLE raindrop_message_pins (
                message_id TEXT NOT NULL PRIMARY KEY,
                channel_id TEXT NOT NULL,
                pinned_by  TEXT NOT NULL,
                pinned_at  TEXT NOT NULL
            )
            """,
            "CREATE INDEX ix_raindrop_message_pins_channel ON raindrop_message_pins (channel_id, pinned_at)"
        ],
        SqlDialect.Postgres =>
        [
            """
            CREATE TABLE raindrop_message_pins (
                message_id varchar(36) NOT NULL PRIMARY KEY,
                channel_id varchar(36) NOT NULL,
                pinned_by  varchar(36) NOT NULL,
                pinned_at  timestamptz NOT NULL
            )
            """,
            "CREATE INDEX ix_raindrop_message_pins_channel ON raindrop_message_pins (channel_id, pinned_at)"
        ],
        SqlDialect.SqlServer =>
        [
            """
            CREATE TABLE raindrop_message_pins (
                message_id varchar(36) NOT NULL PRIMARY KEY,
                channel_id varchar(36) NOT NULL,
                pinned_by  varchar(36) NOT NULL,
                pinned_at  datetime2 NOT NULL
            )
            """,
            "CREATE INDEX ix_raindrop_message_pins_channel ON raindrop_message_pins (channel_id, pinned_at)"
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(dialect))
    };
}
