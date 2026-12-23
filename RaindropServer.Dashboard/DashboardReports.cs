using RaindropServer.Attachments;
using RaindropServer.Channels;
using RaindropServer.Channels.Text;
using RaindropServer.Users;

namespace RaindropServer.Dashboard;

/// <summary>A reported message as the dashboard shows it, with names in place of the ids.</summary>
/// <param name="AuthorState">
/// <c>active</c>, <c>left_preserved</c>, <c>erased</c> or <c>removed</c>: what the page offers to do about the
/// author depends on it.
/// </param>
/// <param name="Place"><c>channel</c>, <c>direct</c> or <c>deleted_channel</c>.</param>
/// <param name="ChannelName">The channel's name when <paramref name="Place"/> is <c>channel</c>.</param>
/// <param name="Status"><c>open</c>, <c>resolved</c> or <c>dismissed</c>.</param>
/// <param name="ResolvedBy">Who closed it; null while open, or when the owner did.</param>
/// <param name="CanDelete">Whether the message is still there, and not a direct one.</param>
/// <param name="Files">The files the message carried; empty for none.</param>
public sealed record DashboardReport(
    Guid ReportId,
    Guid AuthorId,
    string? Author,
    string AuthorState,
    Guid ReporterId,
    string? Reporter,
    string Place,
    string? ChannelName,
    string Body,
    string? Reason,
    DateTime MessageSentAtUtc,
    DateTime ReportedAtUtc,
    string Status,
    string? ResolvedBy,
    DateTime? ResolvedAtUtc,
    string? ResolutionNote,
    bool CanDelete,
    IReadOnlyList<DashboardReportFile> Files);

/// <summary>
/// A file of a reported message, for the owner to know about. The dashboard cannot open one: that takes its key,
/// which stays on the server, and an administrator's app.
/// </summary>
/// <param name="Extension">As declared when it was uploaded; empty for none.</param>
/// <param name="Bytes">The file's own size.</param>
/// <param name="CanOpen">Whether an administrator can still open it in the app.</param>
public sealed record DashboardReportFile(string Extension, long Bytes, bool CanOpen);

/// <param name="NextCursor">For the page after this one; null on the last.</param>
public sealed record DashboardReportPage(IReadOnlyList<DashboardReport> Reports, string? NextCursor);

/// <param name="Status">"resolved", "dismissed", or "open" to reopen it.</param>
/// <param name="Note">Why, at most 500 characters; ignored when reopening.</param>
public sealed record DashboardReportStatus(string? Status, string? Note);

/// <summary>
/// Reviewing reported messages from the dashboard: the page's face of <see cref="MessageReportService"/>'s
/// console methods. Whoever is signed in owns the server, so nothing here checks a permission. Each change is
/// written to the dashboard's audit log by the report's id, never with what the message said: the server holds
/// that text only because a member revealed it, and a log is read by more people than this page.
/// </summary>
public sealed class DashboardReports
{
    private readonly MessageReportService _reports;
    private readonly IMessageReportStore _store;
    private readonly TextChannelService _texts;
    private readonly ITextMessageStore _messages;
    private readonly IChannelStore _channels;
    private readonly IUserStore _users;
    private readonly DashboardOptions _options;

    public DashboardReports(
        MessageReportService reports,
        IMessageReportStore store,
        TextChannelService texts,
        ITextMessageStore messages,
        IChannelStore channels,
        IUserStore users,
        DashboardOptions options)
    {
        _reports = reports;
        _store = store;
        _texts = texts;
        _messages = messages;
        _channels = channels;
        _users = users;
        _options = options;
    }

    /// <summary>One page of the open reports, or of the closed ones, newest reported first.</summary>
    public async Task<DashboardReportPage> ListAsync(string? tab, string? before, CancellationToken cancellationToken)
    {
        ReportStatus[] statuses = tab switch
        {
            null or "" or "open" => [ReportStatus.Open],
            "closed" => [ReportStatus.Resolved, ReportStatus.Dismissed],
            _ => throw ApiException.BadRequest("invalid_query", "Reports are listed as open or closed.")
        };

        var page = await _reports.ListFromConsoleAsync(
            new ListReportsRequest(Guid.Empty, statuses, string.IsNullOrEmpty(before) ? null : before), cancellationToken);

        var lookup = new Lookup(_users, _channels);
        var reports = new List<DashboardReport>(page.Reports.Count);
        foreach (var report in page.Reports)
            reports.Add(await ViewAsync(report, lookup, cancellationToken));

        return new DashboardReportPage(reports, page.NextCursor);
    }

    /// <summary>Resolves, dismisses or reopens a report.</summary>
    public async Task<DashboardReport> SetStatusAsync(
        Guid reportId, DashboardReportStatus request, string owner, CancellationToken cancellationToken)
    {
        ReportStatus? status = request.Status switch
        {
            "open" => ReportStatus.Open,
            "resolved" => ReportStatus.Resolved,
            "dismissed" => ReportStatus.Dismissed,
            _ => null
        };

        var report = await _reports.ResolveFromConsoleAsync(
            new ResolveReportRequest(reportId, status, request.Note), cancellationToken);
        _options.Audit(report.Status == ReportStatus.Open
            ? $"'{owner}' reopened the report {reportId}"
            : $"'{owner}' marked the report {reportId} {ReportStatusNames.Of(report.Status)}");

        return await ViewAsync(report, new Lookup(_users, _channels), cancellationToken);
    }

    /// <summary>
    /// Deletes the message a report is about, for everyone. The report keeps its text and stays as it was.
    /// </summary>
    public async Task DeleteMessageAsync(Guid reportId, string owner, CancellationToken cancellationToken)
    {
        var report = await _store.FindAsync(reportId, cancellationToken)
                     ?? throw ApiException.NotFound("report_not_found", $"There is no report {reportId} on this server.");

        await _texts.DeleteFromConsoleAsync(report.MessageId, cancellationToken);
        _options.Audit($"'{owner}' deleted the message of the report {reportId}");
    }

    private async Task<DashboardReport> ViewAsync(
        MessageReportSummary report, Lookup lookup, CancellationToken cancellationToken)
    {
        var author = await lookup.UserAsync(report.AuthorId, cancellationToken);
        var reporter = await lookup.UserAsync(report.ReporterId, cancellationToken);
        var closer = report.ResolvedBy is { } by ? await lookup.UserAsync(by, cancellationToken) : null;
        var channel = await lookup.ChannelAsync(report.ChannelId, cancellationToken);
        var message = channel is null or { IsDirect: true }
            ? null
            : await _messages.FindByIdAsync(report.MessageId, cancellationToken);

        return new DashboardReport(
            report.ReportId,
            report.AuthorId,
            author?.Username,
            author?.Status switch
            {
                UserStatus.Active => "active",
                UserStatus.LeftDataPreserved => "left_preserved",
                UserStatus.Removed => "removed",
                _ => "erased"
            },
            report.ReporterId,
            reporter?.Username,
            channel is null ? "deleted_channel" : channel.IsDirect ? "direct" : "channel",
            channel is { IsDirect: false } ? channel.Name : null,
            report.Body,
            report.Reason,
            report.MessageSentAtUtc,
            report.ReportedAtUtc,
            ReportStatusNames.Of(report.Status),
            report.ResolvedBy is null ? null : closer?.Username ?? report.ResolvedBy.ToString(),
            report.ResolvedAtUtc,
            report.ResolutionNote,
            message is { IsDeleted: false },
            (report.Files ?? [])
                .Where(file => file.Kind == AttachmentNames.FileKind)
                .Select(file => new DashboardReportFile(
                    file.Extension, AttachmentFormat.PlaintextLength(file.CiphertextSize) ?? 0, file.Key is not null))
                .ToList());
    }

    /// <summary>Accounts and channels, each read once however many reports on a page name it.</summary>
    private sealed class Lookup(IUserStore users, IChannelStore channels)
    {
        private readonly Dictionary<Guid, UserRecord?> _users = [];
        private readonly Dictionary<Guid, ChannelRecord?> _channels = [];

        public async Task<UserRecord?> UserAsync(Guid id, CancellationToken cancellationToken) =>
            _users.TryGetValue(id, out var known) ? known : _users[id] = await users.FindByIdAsync(id, cancellationToken);

        public async Task<ChannelRecord?> ChannelAsync(Guid id, CancellationToken cancellationToken) =>
            _channels.TryGetValue(id, out var known) ? known : _channels[id] = await channels.FindByIdAsync(id, cancellationToken);
    }
}
