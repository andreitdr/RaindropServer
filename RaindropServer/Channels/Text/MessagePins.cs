using RaindropServer.Events;
using RaindropServer.Roles;
using RaindropServer.Users;

namespace RaindropServer.Channels.Text;

/// <summary>A message pinned to its channel.</summary>
/// <param name="MessageId">The pinned message.</param>
/// <param name="ChannelId">Its channel.</param>
/// <param name="PinnedBy">Who pinned it.</param>
/// <param name="PinnedAtUtc">When.</param>
public sealed record MessagePinRecord(Guid MessageId, Guid ChannelId, Guid PinnedBy, DateTime PinnedAtUtc);

/// <summary>Persistence for pinned messages (schema migration 5).</summary>
public interface IMessagePinStore
{
    /// <summary>
    /// Pins a message unless it is pinned already, or its channel already has <paramref name="limit"/> pins.
    /// Returns the pin it has afterwards, or null when there was no room.
    /// </summary>
    Task<MessagePinRecord?> PinAsync(MessagePinRecord pin, int limit, CancellationToken cancellationToken);

    /// <summary>Unpins a message. Returns whether it was pinned.</summary>
    Task<bool> UnpinAsync(Guid messageId, CancellationToken cancellationToken);

    /// <summary>A channel's pins, most recently pinned first.</summary>
    Task<IReadOnlyList<MessagePinRecord>> ListAsync(Guid channelId, CancellationToken cancellationToken);

    Task DeleteForChannelAsync(Guid channelId, CancellationToken cancellationToken);
}

/// <param name="Pin">The pin.</param>
/// <param name="Message">The message, as history gives it.</param>
public sealed record PinnedMessage(MessagePinRecord Pin, ChannelMessage Message);

/// <param name="ChannelId">The channel whose pins changed.</param>
/// <param name="Pins">All of them now, most recently pinned first.</param>
public sealed record PinsEvent(Guid ChannelId, IReadOnlyList<MessagePinRecord> Pins);

/// <summary>
/// Pinning messages to their channel, for everyone to find again. A moderator's job: it needs
/// <see cref="Permission.ManageMessages"/>. The server sees which message is pinned, never what it says.
/// </summary>
public sealed class MessagePinService
{
    /// <summary>A channel's pins changed. Data: <see cref="PinsEvent"/>.</summary>
    public const string PinsUpdated = "pins.updated";

    /// <summary>The most pins one channel may have.</summary>
    public const int MaximumPerChannel = 50;

    private readonly ChannelService _channels;
    private readonly ITextMessageStore _messages;
    private readonly IMessagePinStore _pins;
    private readonly TextChannelService _text;
    private readonly IEventPublisher _events;
    private readonly TimeProvider _time;

    public MessagePinService(
        ChannelService channels,
        ITextMessageStore messages,
        IMessagePinStore pins,
        TextChannelService text,
        IEventPublisher events,
        TimeProvider? time = null)
    {
        _channels = channels;
        _messages = messages;
        _pins = pins;
        _text = text;
        _events = events;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Pins a message. Pinning one that is pinned already returns the pin it has.</summary>
    public async Task<MessagePinRecord> PinAsync(UserSession session, Guid messageId, CancellationToken cancellationToken)
    {
        var (message, access) = await FindAsync(session, messageId, cancellationToken);
        access.Permissions.Require(Permission.ManageMessages, "pin messages here");
        if (message.IsDeleted)
            throw MessageNotFound(messageId);

        var pin = await _pins.PinAsync(
                new MessagePinRecord(message.MessageId, message.ChannelId, session.UserId, MessageClock.Now(_time)),
                MaximumPerChannel, cancellationToken)
            ?? throw ApiException.Conflict("too_many_pins",
                $"A channel can have at most {MaximumPerChannel} pinned messages. Unpin one first.");

        // Deleted while it was being pinned: the deletion took no pin with it, so this one goes now.
        if (await _messages.FindByIdAsync(message.MessageId, cancellationToken) is not { IsDeleted: false })
        {
            await _pins.UnpinAsync(message.MessageId, CancellationToken.None);
            throw MessageNotFound(messageId);
        }

        await PublishAsync(access.Channel, cancellationToken);
        return pin;
    }

    /// <summary>Unpins a message. Returns whether it was pinned.</summary>
    public async Task<bool> UnpinAsync(UserSession session, Guid messageId, CancellationToken cancellationToken)
    {
        var (_, access) = await FindAsync(session, messageId, cancellationToken);
        access.Permissions.Require(Permission.ManageMessages, "unpin messages here");

        if (!await _pins.UnpinAsync(messageId, cancellationToken))
            return false;

        await PublishAsync(access.Channel, cancellationToken);
        return true;
    }

    /// <summary>A channel's pins with their messages, most recently pinned first.</summary>
    public async Task<IReadOnlyList<PinnedMessage>> ListAsync(
        UserSession session, Guid channelId, CancellationToken cancellationToken)
    {
        var access = await _channels.ResolveAsync(session.UserId, channelId, ChannelType.Text, cancellationToken);
        var pins = await _pins.ListAsync(access.Channel.ChannelId, cancellationToken);

        var messages = new List<TextMessageRecord>(pins.Count);
        foreach (var pin in pins)
        {
            if (await _messages.FindByIdAsync(pin.MessageId, cancellationToken) is { IsDeleted: false } message)
                messages.Add(message);
        }

        var described = (await _text.DescribeAsync(messages, cancellationToken)).ToDictionary(m => m.MessageId);
        return pins.Where(pin => described.ContainsKey(pin.MessageId))
            .Select(pin => new PinnedMessage(pin, described[pin.MessageId]))
            .ToList();
    }

    private async Task<(TextMessageRecord Message, ChannelAccess Access)> FindAsync(
        UserSession session, Guid messageId, CancellationToken cancellationToken)
    {
        var message = messageId == Guid.Empty ? null : await _messages.FindByIdAsync(messageId, cancellationToken);
        if (message is null)
            throw MessageNotFound(messageId);

        // Also the check that the caller can see the channel at all.
        var access = await _channels.ResolveAsync(session.UserId, message.ChannelId, ChannelType.Text, cancellationToken);
        return (message, access);
    }

    private async Task PublishAsync(ChannelRecord channel, CancellationToken cancellationToken) =>
        await PublishPinsAsync(_events, _pins, channel, _channels.AudienceFor(channel), cancellationToken);

    /// <summary>Tells everyone who can see <paramref name="channel"/> what is pinned there now.</summary>
    internal static async Task PublishPinsAsync(
        IEventPublisher events, IMessagePinStore pins, ChannelRecord channel, EventAudience audience,
        CancellationToken cancellationToken) =>
        await events.PublishAsync(PinsUpdated,
            new PinsEvent(channel.ChannelId, await pins.ListAsync(channel.ChannelId, cancellationToken)), audience);

    private static ApiException MessageNotFound(Guid messageId) =>
        ApiException.NotFound("message_not_found", $"There is no message {messageId} on this server.");
}

/// <summary>Unpins a message when it is deleted, and a channel's when the channel goes.</summary>
public sealed class MessagePinDeletionListener(
    IMessagePinStore pins, IPermissionResolver permissions, IEventPublisher events) : IMessageDeletionListener
{
    public async Task OnMessageDeletingAsync(MessageDeletion deletion, CancellationToken cancellationToken)
    {
        if (await pins.UnpinAsync(deletion.Message.MessageId, cancellationToken))
            await MessagePinService.PublishPinsAsync(events, pins, deletion.Channel,
                ChannelAudience.For(permissions, deletion.Channel), cancellationToken);
    }

    public Task OnChannelMessagesDeletingAsync(ChannelDeletion deletion, CancellationToken cancellationToken) =>
        pins.DeleteForChannelAsync(deletion.Channel.ChannelId, cancellationToken);
}
