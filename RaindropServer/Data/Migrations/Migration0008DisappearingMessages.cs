namespace RaindropServer.Data.Migrations;

/// <summary>
/// Disappearing messages: how long a channel's messages last, and when each encrypted message and its updates
/// go.
/// </summary>
internal sealed class Migration0008DisappearingMessages : SchemaMigration
{
    public override int Version => 8;

    public override string Name => "disappearing_messages";

    public override IReadOnlyList<string> Statements(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Sqlite =>
        [
            "ALTER TABLE raindrop_channels ADD COLUMN disappear_after_seconds INTEGER NULL",
            "ALTER TABLE raindrop_encrypted_messages ADD COLUMN expires_at TEXT NULL",
            "ALTER TABLE raindrop_message_updates ADD COLUMN expires_at TEXT NULL",
            "CREATE INDEX ix_raindrop_encrypted_messages_expires ON raindrop_encrypted_messages (expires_at)"
        ],
        SqlDialect.Postgres =>
        [
            "ALTER TABLE raindrop_channels ADD COLUMN disappear_after_seconds integer NULL",
            "ALTER TABLE raindrop_encrypted_messages ADD COLUMN expires_at timestamptz NULL",
            "ALTER TABLE raindrop_message_updates ADD COLUMN expires_at timestamptz NULL",
            "CREATE INDEX ix_raindrop_encrypted_messages_expires ON raindrop_encrypted_messages (expires_at)"
        ],
        SqlDialect.SqlServer =>
        [
            "ALTER TABLE raindrop_channels ADD disappear_after_seconds int NULL",
            "ALTER TABLE raindrop_encrypted_messages ADD expires_at datetime2 NULL",
            "ALTER TABLE raindrop_message_updates ADD expires_at datetime2 NULL",
            "CREATE INDEX ix_raindrop_encrypted_messages_expires ON raindrop_encrypted_messages (expires_at)"
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(dialect))
    };
}
