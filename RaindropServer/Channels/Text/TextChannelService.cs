using System.Text;
using RaindropServer.E2ee;
using RaindropServer.Events;
using RaindropServer.Roles;
using RaindropServer.Users;

namespace RaindropServer.Channels.Text;

/// <summary>
/// What happens inside a text channel: posting a message, reading the history, and deleting a
/// message. Every rule lives here, so the services serving it stay thin and the database driver stays dumb.
/// </summary>
/// <remarks>
/// The channel itself — whether it exists, and whether the caller may see it — is
/// <see cref="ChannelService"/>'s business, reached through
/// <see cref="ChannelService.ResolveAsync"/>. This service only ever deals with text channels, and
/// says so on every call, so pointing it at a voice channel is refused rather than half-honoured.
/// </remarks>
public sealed class TextChannelService
{
    private readonly ChannelService _channels;
    private readonly ITextMessageStore _messages;
    private readonly EncryptedMessageGate _gate;
    private readonly ChannelOptions _options;
    private readonly IEventPublisher _events;
    private readonly IReadOnlyList<IMessageDeletionListener> _deletionListeners;
    private readonly IMessageAttachments _attachments;
    private readonly IMessageUpdateStore? _updates;
    private readonly TimeProvider _time;

    public TextChannelService(
        ChannelService channels,
        ITextMessageStore messages,
        IMlsGroupStore groups,
        ChannelOptions options,
        IEventPublisher events,
        IEnumerable<IMessageDeletionListener> deletionListeners,
        IMessageAttachments? attachments = null,
        TimeProvider? time = null,
        IMessageUpdateStore? updates = null)
    {
        _channels = channels;
        _messages = messages;
        _gate = new EncryptedMessageGate(groups, options);
        _options = options;
        _events = events;
        _deletionListeners = deletionListeners.ToList();
        _attachments = attachments ?? new NoMessageAttachments();
        _time = time ?? TimeProvider.System;
        _updates = updates;
    }

    private DateTime UtcNow => MessageClock.Now(_time);

    /// <summary>Posts a message to a text channel on behalf of the caller.</summary>
    public async Task<ChannelMessage> SendAsync(
        UserSession session, SendMessageRequest request, CancellationToken cancellationToken)
    {
        var access = await _channels.ResolveAsync(session.UserId, request.ChannelId, ChannelType.Text, cancellationToken);
        access.Permissions.Require(Permission.SendMessages, "post in this channel");

        if (!_options.AllowPlaintextMessages)
            throw ApiException.BadRequest("encryption_required",
                "This server only accepts end-to-end encrypted messages. Update your client.");

        // Deleted plaintext is archived for the server's owner, so it could not disappear.
        if (access.Channel.DisappearAfterSeconds is not null)
            throw ApiException.BadRequest("encryption_required",
                "Messages here disappear, so they have to be end-to-end encrypted. Update your client.");

        var content = ValidateContent(request.Content);

        var message = new TextMessageRecord
        {
            MessageId = Guid.NewGuid(),
            ChannelId = access.Channel.ChannelId,
            AuthorId = session.UserId,
            Content = content,
            SentAtUtc = UtcNow
        };

        await _messages.InsertAsync(message, cancellationToken);

        var sent = ToContract(message);
        await _events.PublishAsync(ServerEventTypes.MessageCreated, sent, _channels.AudienceFor(access.Channel));

        return sent;
    }

    /// <summary>
    /// Posts an end-to-end encrypted message. The server checks what it can see without reading it:
    /// that it is an MLS application message for this channel's group, sent in the group's current
    /// epoch or one of the last few, from a session bound to one of the author's devices. It stores
    /// and relays the ciphertext as it is.
    /// </summary>
    public async Task<ChannelMessage> SendEncryptedAsync(
        UserSession session, SendEncryptedMessageRequest request, CancellationToken cancellationToken)
    {
        var access = await _channels.ResolveAsync(session.UserId, request.ChannelId, ChannelType.Text, cancellationToken);
        var (deviceId, epoch) = await _gate.CheckAsync(session, access, request.Message, cancellationToken);
        var now = UtcNow;

        var message = new TextMessageRecord
        {
            MessageId = Guid.NewGuid(),
            ChannelId = access.Channel.ChannelId,
            AuthorId = session.UserId,
            Ciphertext = request.Message,
            Epoch = epoch,
            SenderDeviceId = deviceId,
            SentAtUtc = now,
            ExpiresAtUtc = access.Channel.DisappearAfterSeconds is { } seconds ? now.AddSeconds(seconds) : null
        };

        // Files are claimed for the message before it is stored, so two messages can never both carry
        // one, and let go of again if storing it fails.
        IReadOnlyList<MessageAttachment>? attachments = null;
        if (request.AttachmentIds is { Count: > 0 } attachmentIds)
            attachments = await _attachments.AttachAsync(session, access, message.MessageId, attachmentIds, cancellationToken);

        try
        {
            await _messages.InsertAsync(message, cancellationToken);
        }
        catch when (attachments is not null)
        {
            await _attachments.DetachAsync(message.MessageId, CancellationToken.None);
            throw;
        }

        if (attachments is not null)
            await _attachments.OnMessageStoredAsync(message.MessageId, attachments, cancellationToken);

        var sent = ToContract(message, attachments);
        await _events.PublishAsync(ServerEventTypes.MessageCreated, sent, _channels.AudienceFor(access.Channel));

        return sent;
    }

    /// <summary>
    /// Reads one page of the channel, newest page first. The page itself comes back in chronological
    /// order; following <see cref="MessageHistoryResponse.NextCursor"/> walks further into the past
    /// until it comes back null. A page too big to send is cut short, and the cursor leads on from there.
    /// </summary>
    public async Task<MessageHistoryResponse> ReadHistoryAsync(
        UserSession session, MessageHistoryRequest request, CancellationToken cancellationToken)
    {
        var access = await _channels.ResolveAsync(session.UserId, request.ChannelId, ChannelType.Text, cancellationToken);

        if (request.AroundMessageId is not null || request.After is not null)
            return await ReadAroundAsync(access, request, cancellationToken);

        var before = MessageCursor.Decode(request.Before);
        var limit = _options.PageSize(request.Limit);

        // One more than asked for: the extra row is how we know there is a page beyond this one
        // without the client having to make a request that comes back empty.
        var page = await _messages.ReadHistoryAsync(access.Channel.ChannelId, before, limit + 1, cancellationToken);

        var updates = await UpdatesAsync(page, cancellationToken);
        var messages = page.Take(Fit(page.Take(limit), updates, MessagePage.MaximumBytes)).ToList();
        var hasMore = page.Count > messages.Count;

        // The store reads newest first so that paging can start from the end; a client renders the
        // conversation the other way round.
        var oldest = messages.Count > 0 ? messages[^1] : null;
        messages.Reverse();

        return new MessageHistoryResponse(
            access.Channel.ChannelId,
            await DescribeAsync(messages, updates, cancellationToken),
            hasMore && oldest is not null ? MessageCursor.Of(oldest).Encode() : null);
    }

    /// <summary>
    /// The page around a message, or the page after a cursor: what a client reads when it jumps to a
    /// message older than the newest page, and then reads back towards the present.
    /// </summary>
    private async Task<MessageHistoryResponse> ReadAroundAsync(
        ChannelAccess access, MessageHistoryRequest request, CancellationToken cancellationToken)
    {
        var channelId = access.Channel.ChannelId;
        var limit = _options.PageSize(request.Limit);

        if (request.Before is not null || (request.AroundMessageId is not null && request.After is not null))
            throw ApiException.BadRequest("invalid_payload",
                "Ask for one page at a time: around a message, before a cursor, or after one.");

        IReadOnlyList<TextMessageRecord> olderPage;
        IReadOnlyList<TextMessageRecord> newerPage;
        TextMessageRecord? target = null;
        int olderLimit;
        int newerLimit;

        if (request.AroundMessageId is { } aroundId)
        {
            target = aroundId == Guid.Empty ? null : await _messages.FindByIdAsync(aroundId, cancellationToken);

            if (target is null || target.ChannelId != channelId)
                throw ApiException.NotFound("message_not_found", "There is no such message in this channel.");

            olderLimit = (limit - 1) / 2;
            newerLimit = limit - 1 - olderLimit;
            var cursor = MessageCursor.Of(target);

            olderPage = await _messages.ReadHistoryAsync(channelId, cursor, olderLimit + 1, cancellationToken);
            newerPage = await _messages.ReadHistoryAfterAsync(channelId, cursor, newerLimit + 1, cancellationToken);
        }
        else
        {
            var after = MessageCursor.Decode(request.After)!.Value;

            olderLimit = 0;
            newerLimit = limit;
            olderPage = [];
            newerPage = await _messages.ReadHistoryAfterAsync(channelId, after, newerLimit + 1, cancellationToken);
        }

        // Both pages run away from where the reading started, so one too big to send loses its far end,
        // and each side has half the room.
        IEnumerable<TextMessageRecord> middle = target is null ? [] : [target];
        var updates = await UpdatesAsync([.. olderPage, .. middle, .. newerPage], cancellationToken);
        var older = olderPage.Take(Fit(olderPage.Take(olderLimit), updates, MessagePage.MaximumBytes / 2)).ToList();
        var newer = newerPage.Take(Fit(newerPage.Take(newerLimit), updates, MessagePage.MaximumBytes / 2)).ToList();

        // After a cursor, the message it points at is there, so there is always a page before this one.
        var moreOlder = target is null || olderPage.Count > older.Count;
        var moreNewer = newerPage.Count > newer.Count;

        older.Reverse();
        List<TextMessageRecord> messages = [.. older, .. middle, .. newer];

        return new MessageHistoryResponse(
            channelId,
            await DescribeAsync(messages, updates, cancellationToken),
            moreOlder && messages.Count > 0 ? MessageCursor.Of(messages[0]).Encode() : null,
            moreNewer && messages.Count > 0 ? MessageCursor.Of(messages[^1]).Encode() : null);
    }

    /// <summary>The updates to each of <paramref name="messages"/> that has any, oldest first.</summary>
    private async Task<ILookup<Guid, MessageUpdateRecord>> UpdatesAsync(
        IReadOnlyCollection<TextMessageRecord> messages, CancellationToken cancellationToken)
    {
        var ids = messages.Where(message => !message.IsDeleted).Select(message => message.MessageId).ToList();
        var updates = _updates is null || ids.Count == 0
            ? []
            : await _updates.ListForMessagesAsync(ids, cancellationToken);

        return updates.ToLookup(update => update.MessageId);
    }

    /// <summary>How many of <paramref name="messages"/>, with their updates, one response has room for.</summary>
    private static int Fit(
        IEnumerable<TextMessageRecord> messages, ILookup<Guid, MessageUpdateRecord> updates, int bytes) =>
        MessagePage.Fit(messages.Select(message =>
            // Its ids and times, and what it says about its files.
            2048
            + (message.Ciphertext?.Length ?? 0)
            + (message.Content is { } content ? Encoding.UTF8.GetByteCount(content) : 0)
            + updates[message.MessageId].Sum(MessageUpdateService.SizeOf)), bytes);

    /// <summary>
    /// <paramref name="messages"/> as history gives them, with their files and updates, for a service that
    /// hands out messages it found some other way (pins).
    /// </summary>
    internal async Task<List<ChannelMessage>> DescribeAsync(
        IReadOnlyList<TextMessageRecord> messages, CancellationToken cancellationToken) =>
        await DescribeAsync(messages, await UpdatesAsync(messages, cancellationToken), cancellationToken);

    /// <summary>The messages as a client sees them, with their files and updates.</summary>
    private async Task<List<ChannelMessage>> DescribeAsync(
        IReadOnlyList<TextMessageRecord> messages,
        ILookup<Guid, MessageUpdateRecord> updates,
        CancellationToken cancellationToken)
    {
        var withFiles = messages.Where(message => message is { IsEncrypted: true, IsDeleted: false })
            .Select(message => message.MessageId)
            .ToList();
        var attachments = withFiles.Count == 0
            ? null
            : await _attachments.ListAsync(withFiles, cancellationToken);

        return messages.Select(message => ToContract(message,
            attachments is not null && attachments.TryGetValue(message.MessageId, out var files) ? files : null,
            updates[message.MessageId].ToList())).ToList();
    }

    /// <summary>
    /// Deletes a message. The author may always delete their own, whatever permissions they hold;
    /// deleting anybody else's needs <see cref="Permission.ManageMessages"/> in that channel.
    /// The row survives either way — the text is what goes, not the message's place in the
    /// conversation or its link to the author's UUID.
    /// </summary>
    /// <remarks>
    /// The text is handed to every <see cref="IMessageDeletionListener"/> first, which is how a copy
    /// is kept for the server owner. A listener that throws stops the deletion with nothing changed.
    /// The order — listeners, then the write, then the event — means a failure part-way can leave a
    /// preserved copy of a message that is still there, and never a deleted message with no copy.
    /// </remarks>
    public async Task<ChannelMessage> DeleteAsync(
        UserSession session, DeleteMessageRequest request, CancellationToken cancellationToken)
    {
        var message = await RequireMessageAsync(request.MessageId, cancellationToken);

        // Resolving the channel is also the permission check, and answers 404 for a channel the
        // caller cannot see — so a message in one cannot be probed for either.
        var access = await _channels.ResolveAsync(session.UserId, message.ChannelId, ChannelType.Text, cancellationToken);

        if (message.AuthorId != session.UserId)
            access.Permissions.Require(Permission.ManageMessages, "delete other members' messages here");

        return await DeleteCoreAsync(message, access.Channel, session.UserId, cancellationToken);
    }

    /// <summary>
    /// <see cref="DeleteAsync"/> for the server's owner at the dashboard: no permission is checked and nobody
    /// is recorded as having deleted it. Nobody manages a direct channel, so its messages stay their
    /// author's to delete.
    /// </summary>
    public async Task<ChannelMessage> DeleteFromConsoleAsync(Guid messageId, CancellationToken cancellationToken)
    {
        var message = await RequireMessageAsync(messageId, cancellationToken);
        var channel = await _channels.FindAsync(message.ChannelId, cancellationToken)
                      ?? throw MessageNotFound(messageId);

        if (channel.IsDirect)
            throw ApiException.Forbidden("missing_permission", "Only its author can delete a direct message.");

        return await DeleteCoreAsync(message, channel, null, cancellationToken);
    }

    private async Task<ChannelMessage> DeleteCoreAsync(
        TextMessageRecord message, ChannelRecord channel, Guid? deletedBy, CancellationToken cancellationToken)
    {
        // Deleting an already-deleted message is not an error: the caller wanted it gone, and it is.
        if (message.IsDeleted)
            return ToContract(message);

        var deletedAt = UtcNow;

        // Before the text goes, while it can still be read. Not swallowed on failure, unlike other
        // listeners: see IMessageDeletionListener.
        var deletion = new MessageDeletion(message, channel, deletedBy ?? Guid.Empty, deletedAt);
        foreach (var listener in _deletionListeners)
            await listener.OnMessageDeletingAsync(deletion, cancellationToken);

        var deleted = message.AsDeleted(deletedBy, deletedAt);
        await _messages.UpdateAsync(deleted, cancellationToken);

        var tombstone = ToContract(deleted);
        await _events.PublishAsync(ServerEventTypes.MessageDeleted, tombstone, _channels.AudienceFor(channel));

        return tombstone;
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private async Task<TextMessageRecord> RequireMessageAsync(Guid messageId, CancellationToken cancellationToken) =>
        (messageId == Guid.Empty ? null : await _messages.FindByIdAsync(messageId, cancellationToken))
        ?? throw MessageNotFound(messageId);

    private static ApiException MessageNotFound(Guid messageId) =>
        ApiException.NotFound("message_not_found", $"There is no message {messageId} on this server.");

    private string ValidateContent(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            throw ApiException.BadRequest("invalid_message", "A message cannot be empty.");

        var trimmed = content.Trim();

        if (trimmed.Length > _options.MaximumMessageLength)
            throw ApiException.BadRequest("message_too_long",
                $"A message may be at most {_options.MaximumMessageLength} characters long.");

        return trimmed;
    }

    private static ChannelMessage ToContract(
        TextMessageRecord message,
        IReadOnlyList<MessageAttachment>? attachments = null,
        IReadOnlyList<MessageUpdateRecord>? updates = null) => new(
        message.MessageId,
        message.ChannelId,
        message.AuthorId,
        message.Content,
        message.SentAtUtc,
        message.IsDeleted,
        message.DeletedAtUtc,
        message.DeletedBy,
        message.Ciphertext,
        message.Epoch,
        message.SenderDeviceId,
        message.IsDeleted ? null : attachments,
        message.IsDeleted || updates is not { Count: > 0 } ? null : updates,
        message.ExpiresAtUtc);
}
