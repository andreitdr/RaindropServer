namespace RaindropServer.Data.Migrations;

/// <summary>
/// Updates to messages (edits and reactions, which the server cannot tell apart), each tied to the message
/// it updates.
/// </summary>
internal sealed class Migration0004MessageUpdates : SchemaMigration
{
    public override int Version => 4;

    public override string Name => "message_updates";

    public override IReadOnlyList<string> Statements(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Sqlite =>
        [
            """
            CREATE TABLE raindrop_message_updates (
                update_id  TEXT NOT NULL PRIMARY KEY,
                message_id TEXT NOT NULL,
                channel_id TEXT NOT NULL,
                author_id  TEXT NOT NULL,
                device_id  TEXT NOT NULL,
                epoch      INTEGER NOT NULL,
                ciphertext BLOB NOT NULL,
                sent_at    TEXT NOT NULL
            )
            """,
            "CREATE INDEX ix_raindrop_message_updates_message ON raindrop_message_updates (message_id, sent_at)",
            "CREATE INDEX ix_raindrop_message_updates_channel ON raindrop_message_updates (channel_id, sent_at, update_id)"
        ],
        SqlDialect.Postgres =>
        [
            """
            CREATE TABLE raindrop_message_updates (
                update_id  varchar(36) NOT NULL PRIMARY KEY,
                message_id varchar(36) NOT NULL,
                channel_id varchar(36) NOT NULL,
                author_id  varchar(36) NOT NULL,
                device_id  varchar(36) NOT NULL,
                epoch      bigint NOT NULL,
                ciphertext bytea NOT NULL,
                sent_at    timestamptz NOT NULL
            )
            """,
            "CREATE INDEX ix_raindrop_message_updates_message ON raindrop_message_updates (message_id, sent_at)",
            "CREATE INDEX ix_raindrop_message_updates_channel ON raindrop_message_updates (channel_id, sent_at, update_id)"
        ],
        SqlDialect.SqlServer =>
        [
            """
            CREATE TABLE raindrop_message_updates (
                update_id  varchar(36) NOT NULL PRIMARY KEY,
                message_id varchar(36) NOT NULL,
                channel_id varchar(36) NOT NULL,
                author_id  varchar(36) NOT NULL,
                device_id  varchar(36) NOT NULL,
                epoch      bigint NOT NULL,
                ciphertext varbinary(max) NOT NULL,
                sent_at    datetime2 NOT NULL
            )
            """,
            "CREATE INDEX ix_raindrop_message_updates_message ON raindrop_message_updates (message_id, sent_at)",
            "CREATE INDEX ix_raindrop_message_updates_channel ON raindrop_message_updates (channel_id, sent_at, update_id)"
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(dialect))
    };
}
