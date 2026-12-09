using System.Collections.Concurrent;
using RaindropServer.Events;
using RaindropServer.Roles;
using RaindropServer.Users;

namespace RaindropServer.Channels.Text;

/// <param name="ChannelId">The channel they are writing in.</param>
/// <param name="UserId">Who is writing.</param>
public record TypingEvent(Guid ChannelId, Guid UserId);

/// <summary>
/// Tells a channel that somebody is writing in it. Nothing is stored, and nothing says they stopped:
/// clients take it to be true for a few seconds each time they hear it.
/// </summary>
public sealed class TypingService
{
    /// <summary>Somebody is writing. Data: <see cref="TypingEvent"/>.</summary>
    public const string Typing = "typing";

    /// <summary>
    /// The least time between two of one member's being passed on: each goes to everybody in the channel,
    /// and saying it any more often would tell them nothing.
    /// </summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    /// <summary>More members than this remembered at once, and they are all forgotten: the worst that does is pass one on early.</summary>
    private const int MaximumRemembered = 10_000;

    private readonly ChannelService _channels;
    private readonly IEventPublisher _events;
    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _last = new();

    public TypingService(ChannelService channels, IEventPublisher events, TimeProvider? time = null)
    {
        _channels = channels;
        _events = events;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>Says the caller is writing in a text channel they may post in, unless they only just did.</summary>
    public async Task NotifyAsync(UserSession session, Guid channelId, CancellationToken cancellationToken)
    {
        // Before anything is looked up, so that being ignored costs next to nothing.
        var now = _time.GetUtcNow();
        if (_last.TryGetValue(session.UserId, out var last) && now - last < Interval)
            return;

        var access = await _channels.ResolveAsync(session.UserId, channelId, ChannelType.Text, cancellationToken);
        access.Permissions.Require(Permission.SendMessages, "post in this channel");

        if (_last.Count >= MaximumRemembered)
            _last.Clear();
        _last[session.UserId] = now;

        var audience = _channels.AudienceFor(access.Channel);
        await _events.PublishAsync(Typing, new TypingEvent(access.Channel.ChannelId, session.UserId),
            async (userId, token) => userId != session.UserId && await audience(userId, token));
    }
}
