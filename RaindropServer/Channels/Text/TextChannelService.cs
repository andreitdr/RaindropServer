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
    private readonly IMlsGroupStore _groups;
    private readonly ChannelOptions _options;
    private readonly IEventPublisher _events;
    private readonly IReadOnlyList<IMessageDeletionListener> _deletionListeners;
    private readonly IMessageAttachments _attachments;
    private readonly TimeProvider _time;

    public TextChannelService(
        ChannelService channels,
        ITextMessageStore messages,
        IMlsGroupStore groups,
        ChannelOptions options,
        IEventPublisher events,
        IEnumerable<IMessageDeletionListener> deletionListeners,
        IMessageAttachments? attachments = null,
        TimeProvider? time = null)
    {
        _channels = channels;
        _messages = messages;
        _groups = groups;
        _options = options;
        _events = events;
        _deletionListeners = deletionListeners.ToList();
        _attachments = attachments ?? new NoMessageAttachments();
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Now, to the microsecond: the finest a timestamp survives in every supported database (PostgreSQL
    /// keeps no more), so a message's time reads back from the store exactly as it went out in its
    /// event — which read markers and cursors, compared against both, depend on.
    /// </summary>
    private DateTime UtcNow
    {
        get
        {
            var now = _time.GetUtcNow().UtcDateTime;
            return new DateTime(now.Ticks - now.Ticks % (TimeSpan.TicksPerMillisecond / 1000), DateTimeKind.Utc);
        }
    }

    /// <summary>Posts a message to a text channel on behalf of the caller.</summary>
    public async Task<ChannelMessage> SendAsync(
        UserSession session, SendMessageRequest request, CancellationToken cancellationToken)
    {
        var access = await _channels.ResolveAsync(session.UserId, request.ChannelId, ChannelType.Text, cancellationToken);
        access.Permissions.Require(Permission.SendMessages, "post in this channel");

        if (!_options.AllowPlaintextMessages)
            throw ApiException.BadRequest("encryption_required",
                "This server only accepts end-to-end encrypted messages. Update your client.");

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
    /// Reads one page of the channel, newest page first. The page itself comes back in chronological
    /// order; following <see cref="MessageHistoryResponse.NextCursor"/> walks further into the past
    /// until it comes back null.
    /// </summary>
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
        access.Permissions.Require(Permission.SendMessages, "post in this channel");

        if (session.DeviceId is not { } deviceId)
            throw ApiException.Forbidden("device_required",
                "Encrypted messages are sent from a session bound to one of your devices.");

        if (request.Message is not { Length: > 0 } || request.Message.Length > _options.MaximumEncryptedMessageBytes)
            throw ApiException.BadRequest("message_too_long",
                $"An encrypted message may be at most {_options.MaximumEncryptedMessageBytes} bytes.");

        var envelope = MlsFraming.Parse(request.Message);
        if (envelope.WireFormat != MlsWireFormat.PrivateMessage || envelope.ContentType != MlsContentType.Application)
            throw ApiException.BadRequest("invalid_mls_message", "That is not an encrypted MLS application message.");
        var group = await _groups.FindAsync(access.Channel.ChannelId, cancellationToken);
        var generation = group?.Generation ?? await _groups.GenerationAsync(access.Channel.ChannelId, cancellationToken);
        if (envelope.GroupId is null
            || !envelope.GroupId.AsSpan().SequenceEqual(MlsFraming.GroupIdFor(access.Channel.ChannelId, generation)))
            throw ApiException.BadRequest("wrong_group",
                "That message is for a different channel's group, or another generation of this one's.");
        if (group is null)
            throw ApiException.NotFound("group_not_found", "This channel has no encryption group yet.");
        if (await _groups.IsBannedAsync(access.Channel.ChannelId, session.UserId, deviceId, cancellationToken))
            throw ApiException.Forbidden("not_allowed_in_group", "This device is kept out of this channel's group.");
        var epoch = (long)envelope.Epoch;
        if (epoch > group.Epoch || epoch < group.Epoch - _options.MaximumPastEpochs)
            throw ApiException.Conflict("stale_epoch",
                $"The channel's group is at epoch {group.Epoch}; catch up and encrypt again.");

        var message = new TextMessageRecord
        {
            MessageId = Guid.NewGuid(),
            ChannelId = access.Channel.ChannelId,
            AuthorId = session.UserId,
            Ciphertext = request.Message,
            Epoch = epoch,
            SenderDeviceId = deviceId,
            SentAtUtc = UtcNow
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

    public async Task<MessageHistoryResponse> ReadHistoryAsync(
        UserSession session, MessageHistoryRequest request, CancellationToken cancellationToken)
    {
        var access = await _channels.ResolveAsync(session.UserId, request.ChannelId, ChannelType.Text, cancellationToken);

        if (request.AroundMessageId is not null || request.After is not null)
            return await ReadAroundAsync(access, request, cancellationToken);

        var before = MessageCursor.Decode(request.Before);
        var limit = PageSize(request.Limit);

        // One more than asked for: the extra row is how we know there is a page beyond this one
        // without the client having to make a request that comes back empty.
        var page = await _messages.ReadHistoryAsync(access.Channel.ChannelId, before, limit + 1, cancellationToken);

        var hasMore = page.Count > limit;
        var messages = hasMore ? page.Take(limit).ToList() : page.ToList();

        // The store reads newest first so that paging can start from the end; a client renders the
        // conversation the other way round.
        var oldest = messages.Count > 0 ? messages[^1] : null;
        messages.Reverse();

        return new MessageHistoryResponse(
            access.Channel.ChannelId,
            await WithAttachmentsAsync(messages, cancellationToken),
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
        var limit = PageSize(request.Limit);

        if (request.Before is not null || (request.AroundMessageId is not null && request.After is not null))
            throw ApiException.BadRequest("invalid_payload",
                "Ask for one page at a time: around a message, before a cursor, or after one.");

        List<TextMessageRecord> older;
        List<TextMessageRecord> newer;
        bool moreOlder;
        bool moreNewer;

        if (request.AroundMessageId is { } aroundId)
        {
            var target = aroundId == Guid.Empty ? null : await _messages.FindByIdAsync(aroundId, cancellationToken);

            if (target is null || target.ChannelId != channelId)
                throw ApiException.NotFound("message_not_found", "There is no such message in this channel.");

            var olderCount = (limit - 1) / 2;
            var newerCount = limit - 1 - olderCount;
            var cursor = MessageCursor.Of(target);

            var olderPage = await _messages.ReadHistoryAsync(channelId, cursor, olderCount + 1, cancellationToken);
            var newerPage = await _messages.ReadHistoryAfterAsync(channelId, cursor, newerCount + 1, cancellationToken);

            moreOlder = olderPage.Count > olderCount;
            moreNewer = newerPage.Count > newerCount;
            older = olderPage.Take(olderCount).Reverse().Append(target).ToList();
            newer = newerPage.Take(newerCount).ToList();
        }
        else
        {
            var after = MessageCursor.Decode(request.After)!.Value;
            var page = await _messages.ReadHistoryAfterAsync(channelId, after, limit + 1, cancellationToken);

            // The message the cursor points at is there, so there is always a page before this one.
            moreOlder = true;
            moreNewer = page.Count > limit;
            older = [];
            newer = page.Take(limit).ToList();
        }

        var messages = older.Concat(newer).ToList();

        return new MessageHistoryResponse(
            channelId,
            await WithAttachmentsAsync(messages, cancellationToken),
            moreOlder && messages.Count > 0 ? MessageCursor.Of(messages[0]).Encode() : null,
            moreNewer && messages.Count > 0 ? MessageCursor.Of(messages[^1]).Encode() : null);
    }

    private async Task<List<ChannelMessage>> WithAttachmentsAsync(
        IReadOnlyList<TextMessageRecord> messages, CancellationToken cancellationToken)
    {
        var withFiles = messages.Where(message => message is { IsEncrypted: true, IsDeleted: false })
            .Select(message => message.MessageId)
            .ToList();
        var attachments = withFiles.Count == 0
            ? null
            : await _attachments.ListAsync(withFiles, cancellationToken);

        return messages.Select(message => ToContract(message,
            attachments is not null && attachments.TryGetValue(message.MessageId, out var files) ? files : null)).ToList();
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
        var message = request.MessageId == Guid.Empty
            ? null
            : await _messages.FindByIdAsync(request.MessageId, cancellationToken);

        if (message is null)
            throw ApiException.NotFound("message_not_found", $"There is no message {request.MessageId} on this server.");

        // Resolving the channel is also the permission check, and answers 404 for a channel the
        // caller cannot see — so a message in one cannot be probed for either.
        var access = await _channels.ResolveAsync(session.UserId, message.ChannelId, ChannelType.Text, cancellationToken);

        if (message.AuthorId != session.UserId)
            access.Permissions.Require(Permission.ManageMessages, "delete other members' messages here");

        // Deleting an already-deleted message is not an error: the caller wanted it gone, and it is.
        if (message.IsDeleted)
            return ToContract(message);

        var deletedAt = UtcNow;

        // Before the text goes, while it can still be read. Not swallowed on failure, unlike other
        // listeners: see IMessageDeletionListener.
        var deletion = new MessageDeletion(message, access.Channel, session.UserId, deletedAt);
        foreach (var listener in _deletionListeners)
            await listener.OnMessageDeletingAsync(deletion, cancellationToken);

        var deleted = message.AsDeleted(session.UserId, deletedAt);
        await _messages.UpdateAsync(deleted, cancellationToken);

        var tombstone = ToContract(deleted);
        await _events.PublishAsync(ServerEventTypes.MessageDeleted, tombstone, _channels.AudienceFor(access.Channel));

        return tombstone;
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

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

    private int PageSize(int? requested) => requested switch
    {
        null or <= 0 => _options.DefaultHistoryPageSize,
        int n => Math.Min(n, _options.MaximumHistoryPageSize)
    };

    private static ChannelMessage ToContract(
        TextMessageRecord message, IReadOnlyList<MessageAttachment>? attachments = null) => new(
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
        message.IsDeleted ? null : attachments);
}
