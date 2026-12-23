namespace RaindropServer.Data.Migrations;

/// <summary>
/// The files each reported message carried, with the keys the reporter revealed. A row with a key keeps the
/// file in storage after its message is gone; erasing the key lets go of it.
/// </summary>
internal sealed class Migration0012ReportFiles : SchemaMigration
{
    public override int Version => 12;

    public override string Name => "report_files";

    public override IReadOnlyList<string> Statements(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Sqlite =>
        [
            """
            CREATE TABLE raindrop_report_files (
                report_id         TEXT NOT NULL,
                position          INTEGER NOT NULL,
                attachment_id     TEXT NOT NULL,
                kind              TEXT NOT NULL,
                extension         TEXT NOT NULL,
                ciphertext_size   INTEGER NOT NULL,
                ciphertext_sha256 BLOB NOT NULL,
                file_key          BLOB NULL,
                PRIMARY KEY (report_id, position)
            )
            """,
            "CREATE INDEX ix_raindrop_report_files_attachment ON raindrop_report_files (attachment_id)"
        ],
        SqlDialect.Postgres =>
        [
            """
            CREATE TABLE raindrop_report_files (
                report_id         varchar(36) NOT NULL,
                position          integer NOT NULL,
                attachment_id     varchar(36) NOT NULL,
                kind              varchar(32) NOT NULL,
                extension         varchar(32) NOT NULL,
                ciphertext_size   bigint NOT NULL,
                ciphertext_sha256 bytea NOT NULL,
                file_key          bytea NULL,
                PRIMARY KEY (report_id, position)
            )
            """,
            "CREATE INDEX ix_raindrop_report_files_attachment ON raindrop_report_files (attachment_id)"
        ],
        SqlDialect.SqlServer =>
        [
            """
            CREATE TABLE raindrop_report_files (
                report_id         varchar(36) NOT NULL,
                position          int NOT NULL,
                attachment_id     varchar(36) NOT NULL,
                kind              varchar(32) NOT NULL,
                extension         varchar(32) NOT NULL,
                ciphertext_size   bigint NOT NULL,
                ciphertext_sha256 varbinary(32) NOT NULL,
                file_key          varbinary(32) NULL,
                PRIMARY KEY (report_id, position)
            )
            """,
            "CREATE INDEX ix_raindrop_report_files_attachment ON raindrop_report_files (attachment_id)"
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(dialect))
    };
}
