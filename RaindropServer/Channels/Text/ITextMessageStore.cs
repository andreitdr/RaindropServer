namespace RaindropServer.Channels.Text;

/// <summary>
/// Persistence for the messages in text channels. Implemented once per database module, next to
/// <see cref="Users.IUserStore"/> and <see cref="IChannelStore"/>.
/// </summary>
public interface ITextMessageStore
{
    /// <summary>Finds a message by its id, or null when there is no such message.</summary>
    Task<TextMessageRecord?> FindByIdAsync(Guid messageId, CancellationToken cancellationToken);

    /// <summary>Appends a message to its channel.</summary>
    Task InsertAsync(TextMessageRecord message, CancellationToken cancellationToken);

    /// <summary>
    /// Overwrites an existing message row, matched on <see cref="TextMessageRecord.MessageId"/>.
    /// This is how a deletion is written, since deleting keeps the row.
    /// </summary>
    Task UpdateAsync(TextMessageRecord message, CancellationToken cancellationToken);

    /// <summary>
    /// Reads one page of a channel's history, newest first, starting just before
    /// <paramref name="before"/> — or at the newest message when it is null. Tombstones are included:
    /// a deleted message still occupies its place in the conversation.
    /// </summary>
    /// <param name="channelId">The channel to read.</param>
    /// <param name="before">Where the previous page ended, or null to start at the newest message.</param>
    /// <param name="limit">The most messages to return.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    Task<IReadOnlyList<TextMessageRecord>> ReadHistoryAsync(
        Guid channelId, MessageCursor? before, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Reads one page of a channel's history going forward, oldest first, starting just after
    /// <paramref name="after"/>. Tombstones are included. A store written before history could be read
    /// forward refuses.
    /// </summary>
    Task<IReadOnlyList<TextMessageRecord>> ReadHistoryAfterAsync(
        Guid channelId, MessageCursor after, int limit, CancellationToken cancellationToken) =>
        throw new NotSupportedException($"{GetType().Name} cannot read history forward.");

    /// <summary>
    /// The newest message in a channel that is not deleted, leaving out those written by
    /// <paramref name="excludingAuthor"/> when it is given — what a channel's unread state is measured
    /// against. Null when there is none. A store written before read markers refuses.
    /// </summary>
    Task<TextMessageRecord?> FindLatestAsync(
        Guid channelId, Guid? excludingAuthor, CancellationToken cancellationToken) =>
        throw new NotSupportedException($"{GetType().Name} cannot find a channel's latest message.");

    /// <summary>Removes every message in a channel, for when the channel itself is deleted.</summary>
    Task DeleteChannelMessagesAsync(Guid channelId, CancellationToken cancellationToken);

    /// <summary>
    /// Deletes every plaintext message — everything posted before the server required end-to-end
    /// encryption — and returns how many. Encrypted messages are untouched. The owner console's
    /// <c>purge-plaintext</c>; a store that predates encryption refuses.
    /// </summary>
    Task<int> PurgePlaintextAsync(CancellationToken cancellationToken) =>
        throw new NotSupportedException($"{GetType().Name} cannot purge plaintext messages.");

    /// <summary>
    /// Up to <paramref name="limit"/> messages whose <see cref="TextMessageRecord.ExpiresAtUtc"/> is at or before
    /// <paramref name="utcNow"/>, tombstones included, soonest first. A store written before disappearing
    /// messages refuses.
    /// </summary>
    Task<IReadOnlyList<TextMessageRecord>> FindExpiredAsync(DateTime utcNow, int limit, CancellationToken cancellationToken) =>
        throw new NotSupportedException($"{GetType().Name} cannot find expired messages.");

    /// <summary>
    /// Removes messages outright, rows and all: what a disappearing message leaves is nothing, not a tombstone.
    /// Returns how many went.
    /// </summary>
    Task<int> RemoveAsync(IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken) =>
        throw new NotSupportedException($"{GetType().Name} cannot remove messages.");
}
