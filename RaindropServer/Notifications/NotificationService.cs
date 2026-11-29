using RaindropServer.Channels;
using RaindropServer.Channels.Text;
using RaindropServer.Events;
using RaindropServer.Roles;
using RaindropServer.Users;

namespace RaindropServer.Notifications;

/// <summary>
/// One account's read markers and mutes on this server, and its devices' push targets. Everything here
/// belongs to the caller alone: a change is sent to the caller's own streams, every device of theirs
/// at once, and to nobody else.
/// </summary>
/// <remarks>
/// <para>
/// A channel is unread when its newest message from somebody else is after the caller's marker. An
/// account starts with a floor rather than with no marker — set when it registers, or for an account
/// older than read markers the first time it asks — and everything before it counts as read, so
/// neither a new member nor a server that has just gained read markers shows every channel unread.
/// </para>
/// <para>
/// Only text channels have markers. A mute is kept whatever the channel; it is the client that decides
/// not to show a muted channel as unread, and the push dispatcher that decides not to push for one.
/// </para>
/// </remarks>
public sealed class NotificationService
{
    /// <summary>The most characters a push target's tag may have.</summary>
    public const int MaximumTagLength = 64;

    /// <summary>The most characters a gateway token may have.</summary>
    public const int MaximumGatewayTokenLength = 2048;

    private readonly IChannelStore _channels;
    private readonly ChannelService _channelService;
    private readonly IPermissionResolver _permissions;
    private readonly ITextMessageStore _messages;
    private readonly IReadMarkerStore _markers;
    private readonly INotificationMuteStore _mutes;
    private readonly IPushTargetStore _targets;
    private readonly IEventPublisher _events;
    private readonly NotificationOptions _options;
    private readonly PushDispatcher? _push;
    private readonly TimeProvider _time;

    public NotificationService(
        IChannelStore channels,
        ChannelService channelService,
        IPermissionResolver permissions,
        ITextMessageStore messages,
        IReadMarkerStore markers,
        INotificationMuteStore mutes,
        IPushTargetStore targets,
        IEventPublisher events,
        NotificationOptions options,
        PushDispatcher? push = null,
        TimeProvider? time = null)
    {
        _channels = channels;
        _channelService = channelService;
        _permissions = permissions;
        _messages = messages;
        _markers = markers;
        _mutes = mutes;
        _targets = targets;
        _events = events;
        _options = options;
        _push = push;
        _time = time ?? TimeProvider.System;
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    // ── State ────────────────────────────────────────────────────────────────

    /// <summary>The caller's markers and mutes, for every text channel they can see.</summary>
    public async Task<NotificationStateResponse> GetStateAsync(UserSession session, CancellationToken cancellationToken)
    {
        RequireEnabled();
        var userId = session.UserId;
        var (floor, markers) = await MarkersAsync(userId, cancellationToken);
        var mutes = await ActiveMutesAsync(userId, cancellationToken);

        var states = new List<ChannelNotificationState>();

        foreach (var channel in await VisibleTextChannelsAsync(userId, cancellationToken))
        {
            var latest = await _messages.FindLatestAsync(channel.ChannelId, userId, cancellationToken);

            states.Add(new ChannelNotificationState(
                channel.ChannelId,
                latest is null ? null : Position(latest),
                ReadUpTo(markers, floor, channel.ChannelId),
                mutes.TryGetValue(channel.ChannelId, out var mute) ? mute : null));
        }

        return new NotificationStateResponse(
            mutes.TryGetValue(NotificationScope.Server, out var serverMute) ? serverMute : null,
            states);
    }

    // ── Marking read ─────────────────────────────────────────────────────────

    /// <summary>
    /// Moves the caller's marker in a channel up to a message in it; never back. Returns the marker as
    /// it is now, which is later than the message when the caller had already read further.
    /// </summary>
    public async Task<ReadMarker> MarkChannelReadAsync(
        UserSession session, MarkChannelReadRequest request, CancellationToken cancellationToken)
    {
        RequireEnabled();
        // Resolving is the visibility check too: a channel the caller cannot see is not found.
        var access = await _channelService.ResolveAsync(session.UserId, request.ChannelId, ChannelType.Text, cancellationToken);

        var message = request.MessageId == Guid.Empty
            ? null
            : await _messages.FindByIdAsync(request.MessageId, cancellationToken);

        if (message is null || message.ChannelId != access.Channel.ChannelId)
            throw ApiException.NotFound("message_not_found", "There is no such message in this channel.");

        var marker = await AdvanceAsync(session.UserId, access.Channel.ChannelId, Position(message), session.DeviceId, cancellationToken);

        await PublishMarkersAsync(session.UserId, [marker]);
        return marker;
    }

    /// <summary>Moves the caller's marker in every text channel they can see up to its newest message.</summary>
    public async Task<IReadOnlyList<ReadMarker>> MarkServerReadAsync(UserSession session, CancellationToken cancellationToken)
    {
        RequireEnabled();
        var moved = new List<ReadMarker>();

        foreach (var channel in await VisibleTextChannelsAsync(session.UserId, cancellationToken))
        {
            // Anybody's newest message, the caller's own included: that is how far there is to read.
            var latest = await _messages.FindLatestAsync(channel.ChannelId, null, cancellationToken);

            if (latest is not null)
                moved.Add(await AdvanceAsync(session.UserId, channel.ChannelId, Position(latest), session.DeviceId, cancellationToken));
        }

        if (moved.Count > 0)
            await PublishMarkersAsync(session.UserId, moved);

        return moved;
    }

    /// <summary>
    /// The author has plainly read what they replied to: sending a message moves their own marker to
    /// it. Called for every message posted on this server.
    /// </summary>
    internal async Task OnMessageSentAsync(ChannelMessage message, CancellationToken cancellationToken)
    {
        // Off, nothing is kept: no marker moves, and nothing is published.
        if (!_options.Enabled)
            return;

        var marker = await AdvanceAsync(
            message.AuthorId, message.ChannelId, new MessagePosition(message.SentAtUtc, message.MessageId),
            message.SenderDeviceId, cancellationToken);

        await PublishMarkersAsync(message.AuthorId, [marker]);
    }

    // ── Mutes ────────────────────────────────────────────────────────────────

    /// <summary>Mutes or unmutes a channel or the whole server for the caller.</summary>
    public async Task<MuteChange> SetMuteAsync(
        UserSession session, SetMuteRequest request, CancellationToken cancellationToken)
    {
        RequireEnabled();
        if (request.ScopeId != NotificationScope.Server)
            await _channelService.ResolveAsync(session.UserId, request.ScopeId, null, cancellationToken);

        var now = UtcNow;

        if (request.Mute is { UntilUtc: { } until } && until <= now)
            throw ApiException.BadRequest("invalid_mute", "A mute has to end in the future.");

        if (request.Mute is { } mute)
            await _mutes.SetAsync(new NotificationMuteRecord(session.UserId, request.ScopeId, mute.UntilUtc, now), cancellationToken);
        else
            await _mutes.RemoveAsync(session.UserId, request.ScopeId, cancellationToken);

        var change = new MuteChange(request.ScopeId, request.Mute);
        await _events.PublishAsync(NotificationEventTypes.MuteUpdated, change, EventAudiences.Only(session.UserId));

        return change;
    }

    // ── Push targets ─────────────────────────────────────────────────────────

    /// <summary>Registers, or replaces, the push target of the caller's device.</summary>
    public async Task RegisterPushTargetAsync(
        UserSession session, RegisterPushTargetRequest request, CancellationToken cancellationToken)
    {
        RequireEnabled();
        if (session.DeviceId is not { } deviceId)
            throw ApiException.Forbidden("device_required", "Pushes go to a device: bind this session to one first.");

        if (_options.ActiveGateway is null)
            throw ApiException.ServiceUnavailable("push_unavailable", "This server does not send pushes.");

        if (request.Platform is not { } platform
            || request.PayloadKey is not { Length: 32 }
            || string.IsNullOrWhiteSpace(request.GatewayToken) || request.GatewayToken.Length > MaximumGatewayTokenLength
            || string.IsNullOrWhiteSpace(request.Tag) || request.Tag.Length > MaximumTagLength)
            throw ApiException.BadRequest("invalid_push_target",
                "A push target needs a platform, a 32-byte payload key, a gateway token and a tag of at most 64 characters.");

        await _targets.SetAsync(new PushTargetRecord(
            session.UserId, deviceId, platform, request.GatewayToken, request.PayloadKey, request.Tag, UtcNow), cancellationToken);
    }

    /// <summary>Stops pushing to the caller's device.</summary>
    public async Task UnregisterPushTargetAsync(UserSession session, CancellationToken cancellationToken)
    {
        RequireEnabled();
        if (session.DeviceId is { } deviceId)
            await _targets.RemoveAsync(session.UserId, deviceId, cancellationToken);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>Refuses every call while the owner has notifications switched off.</summary>
    private void RequireEnabled()
    {
        if (!_options.Enabled)
            throw ApiException.ServiceUnavailable("notifications_disabled",
                "This server's owner has not turned notifications on.");
    }

    /// <summary>
    /// The account's mutes still in force, by scope. Ended ones are left in the store: they are
    /// harmless, and removing them would be a write on every read.
    /// </summary>
    internal async Task<Dictionary<Guid, NotificationMute>> ActiveMutesAsync(Guid userId, CancellationToken cancellationToken)
    {
        var now = UtcNow;

        return (await _mutes.ListAsync(userId, cancellationToken))
            .Where(mute => mute.IsActive(now))
            .ToDictionary(mute => mute.ScopeId, mute => new NotificationMute(mute.MutedUntilUtc));
    }

    private async Task<ReadMarker> AdvanceAsync(
        Guid userId, Guid channelId, MessagePosition position, Guid? fromDevice, CancellationToken cancellationToken)
    {
        var (floor, markers) = await MarkersAsync(userId, cancellationToken);
        var before = ReadUpTo(markers, floor, channelId);

        var change = await _markers.AdvanceAsync(new ReadMarkerRecord(userId, channelId, position, UtcNow), cancellationToken);
        var after = change.Current.Position > floor ? change.Current.Position : floor;

        // Somebody else's message was unread and now is not: whatever the account's phones show for
        // this channel is stale, so ask them to take it down.
        if (_push is not null && after > before
            && await _messages.FindLatestAsync(channelId, userId, cancellationToken) is { } latest
            && Position(latest) > before && Position(latest) <= after)
            _push.EnqueueClear(userId, channelId, fromDevice);

        return new ReadMarker(channelId, after);
    }

    /// <summary>The account's floor, created the first time it is asked for, and its channel markers.</summary>
    private async Task<(MessagePosition Floor, Dictionary<Guid, MessagePosition> Markers)> MarkersAsync(
        Guid userId, CancellationToken cancellationToken)
    {
        var markers = (await _markers.ListAsync(userId, cancellationToken))
            .ToDictionary(marker => marker.ChannelId, marker => marker.Position);

        if (!markers.Remove(Guid.Empty, out var floor))
        {
            var now = UtcNow;
            var created = await _markers.AdvanceAsync(
                new ReadMarkerRecord(userId, Guid.Empty, new MessagePosition(now, null), now), cancellationToken);
            floor = created.Current.Position;
        }

        return (floor, markers);
    }

    private static MessagePosition ReadUpTo(Dictionary<Guid, MessagePosition> markers, MessagePosition floor, Guid channelId) =>
        markers.TryGetValue(channelId, out var marker) && marker > floor ? marker : floor;

    private async Task<List<ChannelRecord>> VisibleTextChannelsAsync(Guid userId, CancellationToken cancellationToken)
    {
        var visible = new List<ChannelRecord>();

        foreach (var channel in await _channels.ListAsync(cancellationToken))
        {
            if (channel.Type == ChannelType.Text
                && (await _permissions.GetAsync(userId, channel, cancellationToken)).Allows(Permission.ViewChannel))
                visible.Add(channel);
        }

        return visible;
    }

    private Task PublishMarkersAsync(Guid userId, IReadOnlyList<ReadMarker> markers) =>
        _events.PublishAsync(NotificationEventTypes.ReadMarkersUpdated, new ReadMarkersEvent(markers), EventAudiences.Only(userId));

    private static MessagePosition Position(TextMessageRecord message) => new(message.SentAtUtc, message.MessageId);
}
