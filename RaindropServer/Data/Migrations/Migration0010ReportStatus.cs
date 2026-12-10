namespace RaindropServer.Data.Migrations;

/// <summary>
/// Where each report stands: open, resolved or dismissed, and who closed it, when and why. Every existing
/// report starts open. The listing that pages through every channel's reports, newest first, gets an index.
/// </summary>
internal sealed class Migration0010ReportStatus : SchemaMigration
{
    public override int Version => 10;

    public override string Name => "report_status";

    public override IReadOnlyList<string> Statements(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Sqlite =>
        [
            "ALTER TABLE raindrop_message_reports ADD COLUMN status TEXT NOT NULL DEFAULT 'open'",
            "ALTER TABLE raindrop_message_reports ADD COLUMN resolved_by TEXT NULL",
            "ALTER TABLE raindrop_message_reports ADD COLUMN resolved_at TEXT NULL",
            "ALTER TABLE raindrop_message_reports ADD COLUMN resolution_note TEXT NULL",
            "CREATE INDEX ix_raindrop_message_reports_status ON raindrop_message_reports (status, reported_at)",
            "CREATE INDEX ix_raindrop_message_reports_reported ON raindrop_message_reports (reported_at)"
        ],
        SqlDialect.Postgres =>
        [
            "ALTER TABLE raindrop_message_reports ADD COLUMN status varchar(16) NOT NULL DEFAULT 'open'",
            "ALTER TABLE raindrop_message_reports ADD COLUMN resolved_by varchar(36) NULL",
            "ALTER TABLE raindrop_message_reports ADD COLUMN resolved_at timestamptz NULL",
            "ALTER TABLE raindrop_message_reports ADD COLUMN resolution_note text NULL",
            "CREATE INDEX ix_raindrop_message_reports_status ON raindrop_message_reports (status, reported_at)",
            "CREATE INDEX ix_raindrop_message_reports_reported ON raindrop_message_reports (reported_at)"
        ],
        SqlDialect.SqlServer =>
        [
            "ALTER TABLE raindrop_message_reports ADD status varchar(16) NOT NULL CONSTRAINT df_raindrop_message_reports_status DEFAULT 'open'",
            "ALTER TABLE raindrop_message_reports ADD resolved_by varchar(36) NULL",
            "ALTER TABLE raindrop_message_reports ADD resolved_at datetime2 NULL",
            "ALTER TABLE raindrop_message_reports ADD resolution_note nvarchar(max) NULL",
            "CREATE INDEX ix_raindrop_message_reports_status ON raindrop_message_reports (status, reported_at)",
            "CREATE INDEX ix_raindrop_message_reports_reported ON raindrop_message_reports (reported_at)"
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(dialect))
    };
}
