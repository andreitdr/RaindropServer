using System.Buffers.Binary;
using System.Text;
using RaindropServer.E2ee;
using RaindropServer.Events;
using RaindropServer.Roles;
using RaindropServer.Security;
using RaindropServer.Users;

namespace RaindropServer.Channels.Text;

/// <summary>Where a report stands. Stored by name (<see cref="ReportStatusNames"/>), never by number.</summary>
public enum ReportStatus
{
    /// <summary>Nobody has dealt with it yet.</summary>
    Open,

    /// <summary>An administrator acted on it.</summary>
    Resolved,

    /// <summary>An administrator decided it needed nothing.</summary>
    Dismissed
}

/// <summary>The names <see cref="ReportStatus"/> is stored by.</summary>
public static class ReportStatusNames
{
    public static string Of(ReportStatus status) => status switch
    {
        ReportStatus.Resolved => "resolved",
        ReportStatus.Dismissed => "dismissed",
        _ => "open"
    };

    /// <summary>A stored name back to its status; anything unknown reads as open.</summary>
    public static ReportStatus Parse(string? name) => name switch
    {
        "resolved" => ReportStatus.Resolved,
        "dismissed" => ReportStatus.Dismissed,
        _ => ReportStatus.Open
    };
}

/// <summary>A reported message, as administrators see it.</summary>
/// <param name="Body">
/// The text the reporter revealed. Proven to be what the author's device wrote: its attestation
/// verified against the device's registered key when the report was made.
/// </param>
/// <param name="ResolvedBy">Who closed it; null while open, or when the owner closed it at the console or the dashboard.</param>
/// <param name="ResolvedAtUtc">When it was closed; null while open.</param>
/// <param name="ResolutionNote">What whoever closed it wrote.</param>
public sealed record MessageReportRecord(
    Guid ReportId,
    Guid MessageId,
    Guid ChannelId,
    Guid AuthorId,
    Guid SenderDeviceId,
    Guid ReporterId,
    string Body,
    string? Reason,
    DateTime MessageSentAtUtc,
    DateTime ReportedAtUtc,
    ReportStatus Status = ReportStatus.Open,
    Guid? ResolvedBy = null,
    DateTime? ResolvedAtUtc = null,
    string? ResolutionNote = null);

/// <summary>Persistence for message reports.</summary>
public interface IMessageReportStore
{
    Task AddAsync(MessageReportRecord report, CancellationToken cancellationToken);

    /// <summary>A channel's reports, newest first.</summary>
    Task<IReadOnlyList<MessageReportRecord>> ListForChannelAsync(Guid channelId, int limit, CancellationToken cancellationToken);

    /// <summary>Every channel's reports, newest first — for the owner console.</summary>
    Task<IReadOnlyList<MessageReportRecord>> ListRecentAsync(int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Reports newest reported first: one channel's, or every channel's when <paramref name="channelId"/> is
    /// null; only those in <paramref name="statuses"/> unless it is empty; and only those before
    /// <paramref name="before"/>, a (reported at, report id) pair. Refuses by default, so an older driver loads.
    /// </summary>
    Task<IReadOnlyList<MessageReportRecord>> ListAsync(
        Guid? channelId, IReadOnlyCollection<ReportStatus> statuses, MessageCursor? before, int limit,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("This database driver cannot page through reports.");

    /// <summary>One report, or null. Refuses by default, so an older driver loads.</summary>
    Task<MessageReportRecord?> FindAsync(Guid reportId, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This database driver cannot find a report.");

    /// <summary>
    /// Sets a report's status and who closed it, when and why (all null to reopen). False when there is no such
    /// report. Refuses by default, so an older driver loads.
    /// </summary>
    Task<bool> SetStatusAsync(
        Guid reportId, ReportStatus status, Guid? resolvedBy, DateTime? resolvedAtUtc, string? note,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("This database driver cannot change a report.");

    /// <summary>How many reports are in <paramref name="status"/>. Refuses by default, so an older driver loads.</summary>
    Task<long> CountAsync(ReportStatus status, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This database driver cannot count reports.");
}

/// <param name="MessageId">The encrypted message being reported.</param>
/// <param name="Body">Its decrypted text, which the reporter chooses to reveal.</param>
/// <param name="ClientMessageId">From the message's payload, as the sender signed it.</param>
/// <param name="ClientSentAtUnixMs">From the message's payload, as the sender signed it.</param>
/// <param name="Type">The payload type, as the sender signed it (<c>text</c>).</param>
/// <param name="Attestation">The sender device's Ed25519 signature over the above.</param>
/// <param name="Reason">Why it is being reported; optional, at most 500 characters.</param>
/// <param name="Attachments">
/// For a message that carries files: each file's id and ciphertext hash, in the order the message lists
/// them, as the sender signed them. Present means the attestation is a v2 one
/// (<c>raindrop/message-attestation/v2</c>), which covers these too.
/// </param>
/// <param name="UpdateId">
/// When the text is an edit's: the update that made it. Everything signed is then the edit's, by the
/// device that sent it.
/// </param>
public record ReportMessageRequest(
    Guid MessageId,
    string Body,
    string ClientMessageId,
    long ClientSentAtUnixMs,
    string Type,
    byte[] Attestation,
    string? Reason,
    IReadOnlyList<AttestedAttachment>? Attachments = null,
    Guid? UpdateId = null);

/// <summary>A file named in a message's attestation.</summary>
/// <param name="AttachmentId">The file's id on this server.</param>
/// <param name="CiphertextSha256">SHA-256 of its encrypted bytes, as the sender computed it.</param>
public record AttestedAttachment(Guid AttachmentId, byte[] CiphertextSha256);

public record MessageReportSummary(
    Guid ReportId,
    Guid MessageId,
    Guid ChannelId,
    Guid AuthorId,
    Guid SenderDeviceId,
    Guid ReporterId,
    string Body,
    string? Reason,
    DateTime MessageSentAtUtc,
    DateTime ReportedAtUtc,
    ReportStatus Status = ReportStatus.Open,
    Guid? ResolvedBy = null,
    DateTime? ResolvedAtUtc = null,
    string? ResolutionNote = null,
    bool Direct = false);

/// <param name="ChannelId">The channel whose reports to list; <see cref="Guid.Empty"/> for every channel's.</param>
/// <param name="Statuses">Only reports in one of these; empty for every status.</param>
/// <param name="Before">The cursor a previous page ended with; null for the newest reports.</param>
/// <param name="Limit">How many to return; null for the server's default page.</param>
public record ListReportsRequest(
    Guid ChannelId,
    IReadOnlyCollection<ReportStatus>? Statuses = null,
    string? Before = null,
    int? Limit = null);

/// <param name="NextCursor">For the page after this one; null on the last page.</param>
public record ListReportsResponse(IReadOnlyList<MessageReportSummary> Reports, string? NextCursor = null);

/// <param name="ReportId">The report to change.</param>
/// <param name="Status">Resolved or dismissed to close it, open to reopen it; null for a value the wire did not know.</param>
/// <param name="Note">Why, at most 500 characters; ignored when reopening.</param>
public record ResolveReportRequest(Guid ReportId, ReportStatus? Status, string? Note = null);

/// <summary>
/// Reporting end-to-end encrypted messages. The server cannot read a message, so a report brings
/// the text with it, together with the <em>attestation</em> the author's device put inside the
/// encrypted payload: its Ed25519 signature over the channel, the client's message id and send
/// time, the type and the body. The server checks that signature against the key of the device
/// the message came from (<c>raindrop_devices</c>). A reporter can therefore reveal a message, but
/// cannot invent one or change its words.
/// </summary>
/// <remarks>
/// What an attestation proves is authorship: that device wrote those words in that channel. It
/// does not tie them to the exact stored ciphertext, which only group members can decrypt; a
/// reporter could present a different message the same device genuinely sent in the same channel.
/// <para>
/// A message that carries files is attested under a second version, which also signs each file's id
/// and ciphertext hash. Those the server can check against what it stored for the message, so the
/// files a report names are the ones that message really carried.
/// </para>
/// </remarks>
public sealed class MessageReportService
{
    private static readonly byte[] Context = "raindrop/message-attestation/v1\n"u8.ToArray();
    private static readonly byte[] ContextWithFiles = "raindrop/message-attestation/v2\n"u8.ToArray();
    private const int MaximumReasonLength = 500;

    /// <summary>Sent to administrators when a message is reported, whichever channel it was in.</summary>
    public const string MessageReported = "message.reported";

    /// <summary>Sent to the same members when a report is resolved, dismissed or reopened.</summary>
    public const string MessageReportUpdated = "message.report_updated";

    private readonly ChannelService _channels;
    private readonly ITextMessageStore _messages;
    private readonly IDeviceStore _devices;
    private readonly IMessageReportStore _reports;
    private readonly IPermissionResolver _permissions;
    private readonly IEventPublisher _events;
    private readonly ChannelOptions _options;
    private readonly IMessageAttachments _attachments;
    private readonly IMessageUpdateStore? _updates;
    private readonly TimeProvider _time;

    public MessageReportService(
        ChannelService channels,
        ITextMessageStore messages,
        IDeviceStore devices,
        IMessageReportStore reports,
        IPermissionResolver permissions,
        IEventPublisher events,
        ChannelOptions options,
        IMessageAttachments? attachments = null,
        TimeProvider? time = null,
        IMessageUpdateStore? updates = null)
    {
        _channels = channels;
        _messages = messages;
        _devices = devices;
        _reports = reports;
        _permissions = permissions;
        _events = events;
        _options = options;
        _attachments = attachments ?? new NoMessageAttachments();
        _time = time ?? TimeProvider.System;
        _updates = updates;
    }

    /// <summary>Reports an encrypted message, proving its text with the author's attestation.</summary>
    public async Task<MessageReportSummary> ReportAsync(
        UserSession session, ReportMessageRequest request, CancellationToken cancellationToken)
    {
        var message = request.MessageId == Guid.Empty
            ? null
            : await _messages.FindByIdAsync(request.MessageId, cancellationToken);
        if (message is null)
            throw ApiException.NotFound("message_not_found", $"There is no message {request.MessageId} on this server.");

        // Also the check that the reporter can see the channel at all.
        var access = await _channels.ResolveAsync(session.UserId, message.ChannelId, ChannelType.Text, cancellationToken);

        if (!message.IsEncrypted || message.SenderDeviceId is not { } deviceId)
            throw ApiException.BadRequest("not_encrypted",
                "That message is not end-to-end encrypted; the server already has its text.");
        if (string.IsNullOrEmpty(request.Body) || request.Body.Length > _options.MaximumMessageLength)
            throw ApiException.BadRequest("invalid_message", "The reported text is empty or too long.");
        if (request.Reason is { Length: > MaximumReasonLength })
            throw ApiException.BadRequest("invalid_reason", $"A reason is at most {MaximumReasonLength} characters.");

        // Edited: the words are the edit's, and so is the device that signed them.
        if (request.UpdateId is { } updateId)
        {
            var update = _updates is null ? null : await _updates.FindAsync(updateId, cancellationToken);
            if (update is null || update.MessageId != message.MessageId || update.AuthorId != message.AuthorId)
                throw ApiException.NotFound("update_not_found", "That is not an edit of this message by its author.");

            deviceId = update.SenderDeviceId;
        }

        // The device the message came from, even if it has since been revoked: it held that key
        // when it wrote the message.
        var device = await _devices.FindDeviceAsync(message.AuthorId, deviceId, cancellationToken);
        var signed = request.Attachments is { } attested
            ? CanonicalWithFiles(message.ChannelId, request.ClientMessageId ?? "", request.ClientSentAtUnixMs,
                request.Type ?? "", request.Body, attested)
            : Canonical(message.ChannelId, request.ClientMessageId ?? "", request.ClientSentAtUnixMs,
                request.Type ?? "", request.Body);
        if (device is null || !Ed25519Signatures.Verify(device.SignatureKey, signed, request.Attestation ?? []))
            throw ApiException.BadRequest("invalid_attestation",
                "That text is not proven to be what the author's device wrote.");

        if (request.Attachments is { Count: > 0 } files)
            await RequireFilesOfAsync(message.MessageId, files, cancellationToken);

        var report = new MessageReportRecord(
            Guid.NewGuid(), message.MessageId, message.ChannelId, message.AuthorId, deviceId, session.UserId,
            request.Body, string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim(),
            message.SentAtUtc, MessageClock.Now(_time));
        await _reports.AddAsync(report, cancellationToken);

        var summary = ToSummary(report, access.Channel.IsDirect);
        await _events.PublishAsync(MessageReported, summary, Administrators);
        return summary;
    }

    /// <summary>
    /// One page of reports, newest reported first: one channel's, or every channel's, direct channels'
    /// included. Needs <c>administrator</c>: those are the members sent reports as they are made.
    /// </summary>
    public async Task<ListReportsResponse> ListAsync(
        UserSession session, ListReportsRequest request, CancellationToken cancellationToken)
    {
        (await _permissions.GetAsync(session.UserId, null, cancellationToken))
            .Require(Permission.Administrator, "review reported messages");

        // A channel they cannot see (somebody else's direct one) is not found, as everywhere.
        if (request.ChannelId != Guid.Empty)
            await _channels.ResolveAsync(session.UserId, request.ChannelId, ChannelType.Text, cancellationToken);

        return await ListFromConsoleAsync(request, cancellationToken);
    }

    /// <summary>
    /// <see cref="ListAsync"/> for the owner at the console or the dashboard: no permission is checked.
    /// </summary>
    public async Task<ListReportsResponse> ListFromConsoleAsync(
        ListReportsRequest request, CancellationToken cancellationToken)
    {
        Guid? channelId = request.ChannelId == Guid.Empty ? null : request.ChannelId;
        var limit = _options.PageSize(request.Limit);
        var statuses = request.Statuses?.Distinct().ToList() ?? [];

        // One more than asked for: the extra row is how we know there is a page beyond this one.
        var page = await _reports.ListAsync(
            channelId, statuses, MessageCursor.Decode(request.Before), limit + 1, cancellationToken);
        var reports = page.Take(MessagePage.Fit(page.Take(limit).Select(SizeOf), MessagePage.MaximumBytes)).ToList();
        var last = reports.Count > 0 ? reports[^1] : null;
        var hasMore = page.Count > reports.Count;

        var direct = new Dictionary<Guid, bool>();
        foreach (var id in reports.Select(report => report.ChannelId).Distinct())
            direct[id] = (await _channels.FindAsync(id, cancellationToken))?.IsDirect ?? false;

        return new ListReportsResponse(
            reports.Select(report => ToSummary(report, direct[report.ChannelId])).ToList(),
            hasMore && last is not null ? new MessageCursor(last.ReportedAtUtc, last.ReportId).Encode() : null);
    }

    /// <summary>
    /// Resolves, dismisses or reopens a report. Needs <c>administrator</c>: whoever was sent the report may
    /// close it.
    /// </summary>
    public Task<MessageReportSummary> ResolveAsync(
        UserSession session, ResolveReportRequest request, CancellationToken cancellationToken) =>
        ResolveAsync(session.UserId, request, cancellationToken);

    /// <summary>
    /// <see cref="ResolveAsync(UserSession, ResolveReportRequest, CancellationToken)"/> for the owner at the
    /// console or the dashboard: no permission is checked, and nobody is recorded as having closed it.
    /// </summary>
    public Task<MessageReportSummary> ResolveFromConsoleAsync(
        ResolveReportRequest request, CancellationToken cancellationToken) =>
        ResolveAsync((Guid?)null, request, cancellationToken);

    private async Task<MessageReportSummary> ResolveAsync(
        Guid? callerId, ResolveReportRequest request, CancellationToken cancellationToken)
    {
        // First, so a member who may not review reports learns nothing about which ones there are.
        if (callerId is { } caller)
            (await _permissions.GetAsync(caller, null, cancellationToken))
                .Require(Permission.Administrator, "close reports");

        if (request.Status is not { } status)
            throw ApiException.BadRequest("invalid_report_status", "A report is resolved, dismissed or opened again.");

        var note = status == ReportStatus.Open || string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        if (note is { Length: > MaximumReasonLength })
            throw ApiException.BadRequest("invalid_reason", $"A note is at most {MaximumReasonLength} characters.");

        var report = request.ReportId == Guid.Empty ? null : await _reports.FindAsync(request.ReportId, cancellationToken);
        if (report is null)
            throw ReportNotFound(request.ReportId);

        var channel = await _channels.FindAsync(report.ChannelId, cancellationToken);

        if (report.Status == status && (status == ReportStatus.Open || report.ResolutionNote == note))
            return ToSummary(report, channel?.IsDirect ?? false);

        var changed = status == ReportStatus.Open
            ? report with { Status = status, ResolvedBy = null, ResolvedAtUtc = null, ResolutionNote = null }
            : report with { Status = status, ResolvedBy = callerId, ResolvedAtUtc = MessageClock.Now(_time), ResolutionNote = note };

        if (!await _reports.SetStatusAsync(changed.ReportId, changed.Status, changed.ResolvedBy, changed.ResolvedAtUtc,
                changed.ResolutionNote, cancellationToken))
            throw ReportNotFound(request.ReportId);

        var summary = ToSummary(changed, channel?.IsDirect ?? false);
        await _events.PublishAsync(MessageReportUpdated, summary, Administrators);
        return summary;
    }

    /// <summary>What a report adds to a response: its text and reason, plus room for its ids and times.</summary>
    private static int SizeOf(MessageReportRecord report) =>
        Encoding.UTF8.GetByteCount(report.Body)
        + Encoding.UTF8.GetByteCount(report.Reason ?? "")
        + Encoding.UTF8.GetByteCount(report.ResolutionNote ?? "")
        + 512;

    private static ApiException ReportNotFound(Guid reportId) =>
        ApiException.NotFound("report_not_found", $"There is no report {reportId} on this server.");

    /// <summary>
    /// The bytes an attestation signs: the context, then the channel id (lower case), the client
    /// message id, the send time in ms, the type and the body — each text field a 4-byte big-endian
    /// length followed by its UTF-8. Must match <c>MessagePayload.attestationBytes</c> on clients.
    /// </summary>
    public static byte[] Canonical(Guid channelId, string clientMessageId, long sentAtUnixMs, string type, string body) =>
        Canonical(Context, channelId, clientMessageId, sentAtUnixMs, type, body).ToArray();

    /// <summary>
    /// The bytes a v2 attestation signs, for a message carrying files: the v2 context and every field
    /// <see cref="Canonical(Guid, string, long, string, string)"/> has, then a 4-byte big-endian count of
    /// files and, for each in the message's order, its id (lower case, as a length-prefixed field)
    /// followed by the 32 bytes of its ciphertext's SHA-256.
    /// </summary>
    public static byte[] CanonicalWithFiles(
        Guid channelId, string clientMessageId, long sentAtUnixMs, string type, string body,
        IReadOnlyList<AttestedAttachment> attachments)
    {
        var output = Canonical(ContextWithFiles, channelId, clientMessageId, sentAtUnixMs, type, body);
        var count = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(count, (uint)attachments.Count);
        output.AddRange(count);

        foreach (var attachment in attachments)
        {
            if (attachment.CiphertextSha256 is not { Length: 32 })
                throw ApiException.BadRequest("invalid_attestation", "Every attested file needs its 32-byte SHA-256.");

            Field(output, attachment.AttachmentId.ToString("D"));
            output.AddRange(attachment.CiphertextSha256);
        }

        return output.ToArray();
    }

    private static List<byte> Canonical(
        byte[] context, Guid channelId, string clientMessageId, long sentAtUnixMs, string type, string body)
    {
        var output = new List<byte>(context);
        Field(output, channelId.ToString("D"));
        Field(output, clientMessageId);
        var time = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(time, sentAtUnixMs);
        output.AddRange(time);
        Field(output, type);
        Field(output, body);
        return output;
    }

    /// <summary>
    /// Refuses a report whose attested files are not the ones stored with the message — a genuine
    /// attestation of a different message, presented against this one.
    /// </summary>
    private async Task RequireFilesOfAsync(
        Guid messageId, IReadOnlyList<AttestedAttachment> attested, CancellationToken cancellationToken)
    {
        var stored = await _attachments.ListAsync([messageId], cancellationToken);
        var files = stored.TryGetValue(messageId, out var list) ? list : [];

        foreach (var file in attested)
        {
            var match = files.FirstOrDefault(candidate => candidate.AttachmentId == file.AttachmentId);

            if (match?.CiphertextSha256 is not { } hash || !hash.AsSpan().SequenceEqual(file.CiphertextSha256))
                throw ApiException.BadRequest("invalid_attestation",
                    "The files that attestation names are not the ones this message carries.");
        }
    }

    private static void Field(List<byte> output, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var length = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)bytes.Length);
        output.AddRange(length);
        output.AddRange(bytes);
    }

    /// <summary>
    /// Those who review reports, asked server-wide: a direct channel grants its permissions to nobody outside
    /// it, administrators included, and the reporter chose to show them the text.
    /// </summary>
    private async ValueTask<bool> Administrators(Guid userId, CancellationToken cancellationToken) =>
        (await _permissions.GetAsync(userId, null, cancellationToken)).Allows(Permission.Administrator);

    private static MessageReportSummary ToSummary(MessageReportRecord r, bool direct) => new(
        r.ReportId, r.MessageId, r.ChannelId, r.AuthorId, r.SenderDeviceId, r.ReporterId, r.Body, r.Reason,
        r.MessageSentAtUtc, r.ReportedAtUtc, r.Status, r.ResolvedBy, r.ResolvedAtUtc, r.ResolutionNote, direct);
}
