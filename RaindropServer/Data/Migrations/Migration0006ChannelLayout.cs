namespace RaindropServer.Data.Migrations;

/// <summary>
/// Where channels sit and what they are about: a place and a category for each, a topic, and the categories.
/// Every existing channel starts at place 0 in no category, so they keep showing by name.
/// </summary>
internal sealed class Migration0006ChannelLayout : SchemaMigration
{
    public override int Version => 6;

    public override string Name => "channel_layout";

    public override IReadOnlyList<string> Statements(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Sqlite =>
        [
            "ALTER TABLE raindrop_channels ADD COLUMN sort_order INTEGER NOT NULL DEFAULT 0",
            "ALTER TABLE raindrop_channels ADD COLUMN category_id TEXT NULL",
            "ALTER TABLE raindrop_channels ADD COLUMN topic TEXT NULL",
            """
            CREATE TABLE raindrop_channel_categories (
                category_id TEXT NOT NULL PRIMARY KEY,
                name        TEXT NOT NULL,
                sort_order  INTEGER NOT NULL,
                created_at  TEXT NOT NULL
            )
            """
        ],
        SqlDialect.Postgres =>
        [
            "ALTER TABLE raindrop_channels ADD COLUMN sort_order integer NOT NULL DEFAULT 0",
            "ALTER TABLE raindrop_channels ADD COLUMN category_id varchar(36) NULL",
            "ALTER TABLE raindrop_channels ADD COLUMN topic varchar(1024) NULL",
            """
            CREATE TABLE raindrop_channel_categories (
                category_id varchar(36) NOT NULL PRIMARY KEY,
                name        varchar(64) NOT NULL,
                sort_order  integer NOT NULL,
                created_at  timestamptz NOT NULL
            )
            """
        ],
        SqlDialect.SqlServer =>
        [
            "ALTER TABLE raindrop_channels ADD sort_order int NOT NULL CONSTRAINT df_raindrop_channels_sort_order DEFAULT 0",
            "ALTER TABLE raindrop_channels ADD category_id varchar(36) NULL",
            "ALTER TABLE raindrop_channels ADD topic nvarchar(1024) NULL",
            """
            CREATE TABLE raindrop_channel_categories (
                category_id varchar(36) NOT NULL PRIMARY KEY,
                name        nvarchar(64) NOT NULL,
                sort_order  int NOT NULL,
                created_at  datetime2 NOT NULL
            )
            """
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(dialect))
    };
}
