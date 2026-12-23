using System.Data.Common;
using RaindropServer.Channels.Text;

namespace RaindropServer.Data.Relational;

/// <summary>
/// The <see cref="IMessageReportStore"/> every SQL driver shares. The one table on the server that
/// holds the text of end-to-end encrypted messages — only what a member chose to reveal by
/// reporting it. The keys of the files those messages carried are in <see cref="FilesTable"/>.
/// </summary>
internal sealed class RelationalMessageReportStore : RelationalStore, IMessageReportStore
{
    public const string Table = "raindrop_message_reports";

    /// <summary>The files of reported messages. A row with a key keeps its file from being removed.</summary>
    public const string FilesTable = "raindrop_report_files";

    private const string Columns =
        "report_id, message_id, channel_id, author_id, device_id, reporter_id, body, reason, sent_at, reported_at, " +
        "status, resolved_by, resolved_at, resolution_note";

    private const string FileColumns = "attachment_id, kind, extension, ciphertext_size, ciphertext_sha256, file_key";

    public RelationalMessageReportStore(RelationalDatabaseDriver driver, string connectionString)
        : base(driver, connectionString)
    {
    }

    public Task AddAsync(MessageReportRecord report, CancellationToken cancellationToken) =>
        AddAsync(report, [], cancellationToken);

    public Task AddAsync(
        MessageReportRecord report, IReadOnlyList<ReportedFile> files, CancellationToken cancellationToken) =>
        InTransactionAsync(async (connection, transaction) =>
        {
            await using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                command.CommandText =
                    $"""
                     INSERT INTO {Table} ({Columns})
                     VALUES (@report_id, @message_id, @channel_id, @author_id, @device_id, @reporter_id, @body, @reason, @sent_at, @reported_at,
                             @status, @resolved_by, @resolved_at, @resolution_note)
                     """;
                BindReport(command, report);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            for (var position = 0; position < files.Count; position++)
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText =
                    $"""
                     INSERT INTO {FilesTable} (report_id, position, {FileColumns})
                     VALUES (@report_id, @position, @attachment_id, @kind, @extension, @ciphertext_size, @ciphertext_sha256, @file_key)
                     """;
                var file = files[position];
                AddValue(command, "@report_id", report.ReportId.ToString());
                AddValue(command, "@position", position);
                AddValue(command, "@attachment_id", file.AttachmentId.ToString());
                AddValue(command, "@kind", file.Kind);
                AddValue(command, "@extension", file.Extension);
                AddValue(command, "@ciphertext_size", file.CiphertextSize);
                AddBytes(command, "@ciphertext_sha256", file.CiphertextSha256);
                AddBytes(command, "@file_key", file.Key);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            return true;
        }, cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<ReportedFile>>> ListFilesAsync(
        IReadOnlyCollection<Guid> reportIds, CancellationToken cancellationToken)
    {
        var ids = reportIds.Distinct().ToList();
        if (ids.Count == 0)
            return new Dictionary<Guid, IReadOnlyList<ReportedFile>>();

        var parameters = string.Join(", ", ids.Select((_, index) => $"@r{index}"));
        var rows = await ReadManyAsync(
            $"SELECT report_id, {FileColumns} FROM {FilesTable} WHERE report_id IN ({parameters}) ORDER BY report_id, position",
            command =>
            {
                for (var index = 0; index < ids.Count; index++)
                    AddValue(command, $"@r{index}", ids[index].ToString());
            },
            reader => (
                ReportId: Guid.Parse(reader.GetString(0)),
                File: new ReportedFile(
                    Guid.Parse(reader.GetString(1)),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetInt64(4),
                    (byte[])reader.GetValue(5),
                    reader.IsDBNull(6) ? null : (byte[])reader.GetValue(6))),
            cancellationToken);

        return rows
            .GroupBy(row => row.ReportId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<ReportedFile>)group.Select(row => row.File).ToList());
    }

    public Task<int> EraseFileKeysAsync(DateTime closedBeforeUtc, CancellationToken cancellationToken) =>
        ExecuteAsync(
            $"""
             UPDATE {FilesTable} SET file_key = NULL
             WHERE file_key IS NOT NULL AND EXISTS (
                 SELECT 1 FROM {Table} closed
                 WHERE closed.report_id = {FilesTable}.report_id AND closed.status <> @open AND closed.resolved_at < @before)
             """,
            command =>
            {
                AddValue(command, "@open", ReportStatusNames.Of(ReportStatus.Open));
                AddTimestamp(command, "@before", closedBeforeUtc);
            },
            cancellationToken);

    private void BindReport(DbCommand command, MessageReportRecord report)
    {
        AddValue(command, "@report_id", report.ReportId.ToString());
        AddValue(command, "@message_id", report.MessageId.ToString());
        AddValue(command, "@channel_id", report.ChannelId.ToString());
        AddValue(command, "@author_id", report.AuthorId.ToString());
        AddValue(command, "@device_id", report.SenderDeviceId.ToString());
        AddValue(command, "@reporter_id", report.ReporterId.ToString());
        AddValue(command, "@body", report.Body);
        AddValue(command, "@reason", report.Reason);
        AddTimestamp(command, "@sent_at", report.MessageSentAtUtc);
        AddTimestamp(command, "@reported_at", report.ReportedAtUtc);
        AddValue(command, "@status", ReportStatusNames.Of(report.Status));
        AddValue(command, "@resolved_by", report.ResolvedBy?.ToString());
        AddTimestamp(command, "@resolved_at", report.ResolvedAtUtc);
        AddValue(command, "@resolution_note", report.ResolutionNote);
    }

    public Task<IReadOnlyList<MessageReportRecord>> ListForChannelAsync(Guid channelId, int limit, CancellationToken cancellationToken) =>
        ReadManyAsync(
            Driver.ApplyRowLimit($"SELECT {Columns} FROM {Table} WHERE channel_id = @channel_id ORDER BY reported_at DESC, report_id DESC", "@limit"),
            command =>
            {
                AddValue(command, "@channel_id", channelId.ToString());
                AddValue(command, "@limit", limit);
            },
            Read,
            cancellationToken);

    public Task<IReadOnlyList<MessageReportRecord>> ListRecentAsync(int limit, CancellationToken cancellationToken) =>
        ReadManyAsync(
            Driver.ApplyRowLimit($"SELECT {Columns} FROM {Table} ORDER BY reported_at DESC, report_id DESC", "@limit"),
            command => AddValue(command, "@limit", limit),
            Read,
            cancellationToken);

    public Task<IReadOnlyList<MessageReportRecord>> ListAsync(
        Guid? channelId, IReadOnlyCollection<ReportStatus> statuses, MessageCursor? before, int limit,
        CancellationToken cancellationToken)
    {
        var names = statuses.Select(ReportStatusNames.Of).Distinct().ToArray();
        var conditions = new List<string>();

        if (channelId is not null)
            conditions.Add("channel_id = @channel_id");
        if (names.Length > 0)
            conditions.Add($"status IN ({string.Join(", ", names.Select((_, index) => $"@s{index}"))})");
        if (before is not null)
            conditions.Add("(reported_at < @before_at OR (reported_at = @before_at AND report_id < @before_id))");

        var where = conditions.Count == 0 ? "" : $"WHERE {string.Join(" AND ", conditions)} ";

        return ReadManyAsync(
            Driver.ApplyRowLimit($"SELECT {Columns} FROM {Table} {where}ORDER BY reported_at DESC, report_id DESC", "@limit"),
            command =>
            {
                if (channelId is { } channel)
                    AddValue(command, "@channel_id", channel.ToString());

                for (var index = 0; index < names.Length; index++)
                    AddValue(command, $"@s{index}", names[index]);

                if (before is { } cursor)
                {
                    AddTimestamp(command, "@before_at", cursor.SentAtUtc);
                    AddValue(command, "@before_id", cursor.MessageId.ToString());
                }

                AddValue(command, "@limit", limit);
            },
            Read,
            cancellationToken);
    }

    public Task<MessageReportRecord?> FindAsync(Guid reportId, CancellationToken cancellationToken) =>
        FindOneAsync(
            $"SELECT {Columns} FROM {Table} WHERE report_id = @report_id",
            command => AddValue(command, "@report_id", reportId.ToString()),
            Read,
            cancellationToken);

    public async Task<bool> SetStatusAsync(
        Guid reportId, ReportStatus status, Guid? resolvedBy, DateTime? resolvedAtUtc, string? note,
        CancellationToken cancellationToken) =>
        await ExecuteAsync(
            $"""
             UPDATE {Table}
             SET status = @status, resolved_by = @resolved_by, resolved_at = @resolved_at, resolution_note = @resolution_note
             WHERE report_id = @report_id
             """,
            command =>
            {
                AddValue(command, "@status", ReportStatusNames.Of(status));
                AddValue(command, "@resolved_by", resolvedBy?.ToString());
                AddTimestamp(command, "@resolved_at", resolvedAtUtc);
                AddValue(command, "@resolution_note", note);
                AddValue(command, "@report_id", reportId.ToString());
            },
            cancellationToken) > 0;

    public async Task<long> CountAsync(ReportStatus status, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();

        command.CommandText = $"SELECT COUNT(*) FROM {Table} WHERE status = @status";
        AddValue(command, "@status", ReportStatusNames.Of(status));

        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
    }

    private MessageReportRecord Read(DbDataReader reader) => new(
        Guid.Parse(reader.GetString(0)),
        Guid.Parse(reader.GetString(1)),
        Guid.Parse(reader.GetString(2)),
        Guid.Parse(reader.GetString(3)),
        Guid.Parse(reader.GetString(4)),
        Guid.Parse(reader.GetString(5)),
        reader.GetString(6),
        reader.IsDBNull(7) ? null : reader.GetString(7),
        Driver.ReadTimestamp(reader, 8),
        Driver.ReadTimestamp(reader, 9),
        ReportStatusNames.Parse(reader.GetString(10)),
        reader.IsDBNull(11) ? null : Guid.Parse(reader.GetString(11)),
        reader.IsDBNull(12) ? null : Driver.ReadTimestamp(reader, 12),
        reader.IsDBNull(13) ? null : reader.GetString(13));
}
