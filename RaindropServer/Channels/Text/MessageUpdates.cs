using RaindropServer.E2ee;
using RaindropServer.Events;
using RaindropServer.Roles;
using RaindropServer.Users;

namespace RaindropServer.Channels.Text;

/// <summary>
/// An update to a message: an edit by its author or somebody's reaction, which the server cannot tell
/// apart. It is not a message: it takes no place in the timeline, pushes nothing and makes nothing unread.
/// </summary>
/// <param name="UpdateId">The server-generated id of this update.</param>
/// <param name="MessageId">The message it updates.</param>
/// <param name="ChannelId">That message's channel.</param>
/// <param name="AuthorId">Who sent it. Clients check for themselves, from the encryption.</param>
/// <param name="SenderDeviceId">Which of their devices.</param>
/// <param name="Epoch">The MLS epoch it was sent in.</param>
/// <param name="Ciphertext">The MLS application message, exactly as the device produced it.</param>
/// <param name="SentAtUtc">When the server accepted it; updates to a message apply in this order.</param>
public sealed record MessageUpdateRecord(
    Guid UpdateId,
    Guid MessageId,
    Guid ChannelId,
    Guid AuthorId,
    Guid SenderDeviceId,
    long Epoch,
    byte[] Ciphertext,
    DateTime SentAtUtc,
    DateTime? ExpiresAtUtc = null);

/// <summary>Persistence for updates to messages.</summary>
public interface IMessageUpdateStore
{
    Task<MessageUpdateRecord?> FindAsync(Guid updateId, CancellationToken cancellationToken);

    Task InsertAsync(MessageUpdateRecord update, CancellationToken cancellationToken);

    /// <summary>Removes an update, leaving nothing of it. Returns whether it was there.</summary>
    Task<bool> DeleteAsync(Guid updateId, CancellationToken cancellationToken);

    /// <summary>Every update to any of these messages, oldest first.</summary>
    Task<IReadOnlyList<MessageUpdateRecord>> ListForMessagesAsync(
        IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken);

    /// <summary>
    /// One page of a channel's updates, newest first, starting just before <paramref name="before"/> or at
    /// the newest. The cursor holds an update's time and id.
    /// </summary>
    Task<IReadOnlyList<MessageUpdateRecord>> ReadChannelAsync(
        Guid channelId, MessageCursor? before, int limit, CancellationToken cancellationToken);

    Task DeleteForMessageAsync(Guid messageId, CancellationToken cancellationToken);

    Task DeleteForChannelAsync(Guid channelId, CancellationToken cancellationToken);
}

/// <param name="MessageId">The message to update.</param>
/// <param name="Update">The MLS application message the sender's device encrypted for the channel's group.</param>
public record SendMessageUpdateRequest(Guid MessageId, byte[] Update);

/// <param name="ChannelId">The channel whose updates to read.</param>
/// <param name="Before">The previous page's <c>NextCursor</c>, or null for the newest.</param>
/// <param name="Limit">As <see cref="MessageHistoryRequest.Limit"/>.</param>
public record ListMessageUpdatesRequest(Guid ChannelId, string? Before = null, int? Limit = null);

/// <param name="Updates">The page, oldest first.</param>
/// <param name="NextCursor">For the page before this one; null at the channel's first update.</param>
public record ListMessageUpdatesResponse(IReadOnlyList<MessageUpdateRecord> Updates, string? NextCursor);

/// <param name="ChannelId">The channel the message is in.</param>
/// <param name="MessageId">The message that was updated.</param>
/// <param name="UpdateId">The update that is gone.</param>
public record MessageUpdateRemovedEvent(Guid ChannelId, Guid MessageId, Guid UpdateId);

/// <summary>
/// Editing messages and reacting to them. Both are encrypted the same way and look the same from here:
/// the server ties each update to its message, hands them out together, and leaves it to the members'
/// devices to check that an edit comes from the message's own author.
/// </summary>
public sealed class MessageUpdateService
{
    /// <summary>A message was edited or reacted to. Data: <see cref="MessageUpdateRecord"/>.</summary>
    public const string MessageUpdated = "message.updated";

    /// <summary>An update was taken back. Data: <see cref="MessageUpdateRemovedEvent"/>.</summary>
    public const string MessageUpdateRemoved = "message.update_removed";

    /// <summary>The most updates one member may have on one message.</summary>
    public const int MaximumPerMember = 30;

    /// <summary>
    /// The most updates a message may have from members other than its author, so that they can never keep
    /// its author from editing it.
    /// </summary>
    public const int MaximumPerMessage = 100;

    /// <summary>
    /// The most room a message's updates may take, in bytes of ciphertext: once for its author's and once
    /// for everybody else's. A message with everything it can have then still fits in one response.
    /// </summary>
    public const int MaximumBytesPerMessage = 256 * 1024;

    private readonly ChannelService _channels;
    private readonly ITextMessageStore _messages;
    private readonly IMessageUpdateStore _updates;
    private readonly ChannelOptions _options;
    private readonly IEventPublisher _events;
    private readonly EncryptedMessageGate _gate;
    private readonly TimeProvider _time;

    public MessageUpdateService(
        ChannelService channels,
        ITextMessageStore messages,
        IMessageUpdateStore updates,
        IMlsGroupStore groups,
        ChannelOptions options,
        IEventPublisher events,
        TimeProvider? time = null)
    {
        _channels = channels;
        _messages = messages;
        _updates = updates;
        _options = options;
        _events = events;
        _gate = new EncryptedMessageGate(groups, options);
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Updates a message: whatever posting in its channel needs, and not too often.</summary>
    public async Task<MessageUpdateRecord> SendAsync(
        UserSession session, SendMessageUpdateRequest request, CancellationToken cancellationToken)
    {
        var message = request.MessageId == Guid.Empty
            ? null
            : await _messages.FindByIdAsync(request.MessageId, cancellationToken);
        if (message is null)
            throw MessageNotFound(request.MessageId);

        // Also the check that the caller can see the channel at all.
        var access = await _channels.ResolveAsync(session.UserId, message.ChannelId, ChannelType.Text, cancellationToken);
        if (message.IsDeleted)
            throw MessageNotFound(request.MessageId);

        var (deviceId, epoch) = await _gate.CheckAsync(session, access, request.Update, cancellationToken);
        await RequireRoomAsync(session, message, request.Update.Length, cancellationToken);

        var update = new MessageUpdateRecord(
            Guid.NewGuid(), message.MessageId, message.ChannelId, session.UserId, deviceId, epoch, request.Update,
            MessageClock.Now(_time), message.ExpiresAtUtc);
        await _updates.InsertAsync(update, cancellationToken);

        // Deleted while the update was on its way in: the deletion has been and gone, so nothing else would
        // ever take the update with it.
        if (await _messages.FindByIdAsync(message.MessageId, cancellationToken) is not { IsDeleted: false })
        {
            await _updates.DeleteAsync(update.UpdateId, CancellationToken.None);
            throw MessageNotFound(request.MessageId);
        }

        await _events.PublishAsync(MessageUpdated, update, _channels.AudienceFor(access.Channel));
        return update;
    }

    /// <summary>
    /// Takes an update back: the caller's own, or anybody's with <see cref="Permission.ManageMessages"/>.
    /// Returns whether there was one, since taking back what is already gone is not an error.
    /// </summary>
    public async Task<bool> DeleteAsync(UserSession session, Guid updateId, CancellationToken cancellationToken)
    {
        var update = updateId == Guid.Empty ? null : await _updates.FindAsync(updateId, cancellationToken);
        if (update is null)
            return false;

        var access = await _channels.ResolveAsync(session.UserId, update.ChannelId, ChannelType.Text, cancellationToken);
        if (update.AuthorId != session.UserId)
            access.Permissions.Require(Permission.ManageMessages, "remove other members' reactions here");

        if (!await _updates.DeleteAsync(updateId, cancellationToken))
            return false;

        await _events.PublishAsync(MessageUpdateRemoved,
            new MessageUpdateRemovedEvent(update.ChannelId, update.MessageId, update.UpdateId),
            _channels.AudienceFor(access.Channel));
        return true;
    }

    /// <summary>One page of a channel's updates, newest page first, for a device that was away.</summary>
    public async Task<ListMessageUpdatesResponse> ListAsync(
        UserSession session, ListMessageUpdatesRequest request, CancellationToken cancellationToken)
    {
        var access = await _channels.ResolveAsync(session.UserId, request.ChannelId, ChannelType.Text, cancellationToken);
        var limit = _options.PageSize(request.Limit);

        // One more than asked for: the extra row is how we know there is a page beyond this one.
        var page = await _updates.ReadChannelAsync(
            access.Channel.ChannelId, MessageCursor.Decode(request.Before), limit + 1, cancellationToken);
        var updates = page.Take(MessagePage.Fit(page.Take(limit).Select(SizeOf), MessagePage.MaximumBytes)).ToList();
        var oldest = updates.Count > 0 ? updates[^1] : null;
        var hasMore = page.Count > updates.Count;
        updates.Reverse();

        return new ListMessageUpdatesResponse(updates,
            hasMore && oldest is not null ? new MessageCursor(oldest.SentAtUtc, oldest.UpdateId).Encode() : null);
    }

    /// <summary>What an update adds to a response, its ids and times included.</summary>
    internal static int SizeOf(MessageUpdateRecord update) => update.Ciphertext.Length + 256;

    private async Task RequireRoomAsync(
        UserSession session, TextMessageRecord message, int size, CancellationToken cancellationToken)
    {
        // The author's updates are counted apart from everybody else's: see MaximumPerMessage.
        var byAuthor = session.UserId == message.AuthorId;
        var sharing = (await _updates.ListForMessagesAsync([message.MessageId], cancellationToken))
            .Where(update => update.AuthorId == message.AuthorId == byAuthor)
            .ToList();

        if (sharing.Count(update => update.AuthorId == session.UserId) >= MaximumPerMember
            || (!byAuthor && sharing.Count >= MaximumPerMessage)
            || sharing.Sum(update => (long)update.Ciphertext.Length) + size > MaximumBytesPerMessage)
            throw ApiException.Conflict("too_many_updates", "That message cannot be edited or reacted to any more.");
    }

    private static ApiException MessageNotFound(Guid messageId) =>
        ApiException.NotFound("message_not_found", $"There is no message {messageId} on this server.");
}

/// <summary>Takes a message's updates with it when it is deleted, and a channel's with the channel.</summary>
public sealed class MessageUpdateDeletionListener(IMessageUpdateStore updates) : IMessageDeletionListener
{
    public Task OnMessageDeletingAsync(MessageDeletion deletion, CancellationToken cancellationToken) =>
        updates.DeleteForMessageAsync(deletion.Message.MessageId, cancellationToken);

    public Task OnChannelMessagesDeletingAsync(ChannelDeletion deletion, CancellationToken cancellationToken) =>
        updates.DeleteForChannelAsync(deletion.Channel.ChannelId, cancellationToken);
}

/// <summary>Keeping a page small enough for the transport to send.</summary>
internal static class MessagePage
{
    /// <summary>
    /// The most one page may take up. The gRPC layer sends nothing over a mebibyte, so this leaves room for
    /// the encoding and for the one message that may go over it on its own.
    /// </summary>
    public const int MaximumBytes = 384 * 1024;

    /// <summary>How many of the items of these sizes fit in <paramref name="bytes"/>, in order: always at least one.</summary>
    public static int Fit(IEnumerable<int> sizes, int bytes)
    {
        var count = 0;
        long total = 0;

        foreach (var size in sizes)
        {
            total += size;
            if (count > 0 && total > bytes)
                break;
            count++;
        }

        return count;
    }
}
