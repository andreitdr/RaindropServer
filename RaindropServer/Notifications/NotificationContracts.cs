namespace RaindropServer.Notifications;

/// <summary>A mute in force.</summary>
/// <param name="UntilUtc">When it ends; null for until it is turned off.</param>
public sealed record NotificationMute(DateTime? UntilUtc);

/// <summary>One channel, as the caller's notifications see it.</summary>
/// <param name="ChannelId">The text channel.</param>
/// <param name="Latest">The newest message the caller did not write and that is not deleted; null for none.</param>
/// <param name="ReadUpTo">Everything up to here has been read.</param>
/// <param name="Mute">The channel's own mute; null when it is not muted.</param>
public sealed record ChannelNotificationState(
    Guid ChannelId, MessagePosition? Latest, MessagePosition ReadUpTo, NotificationMute? Mute);

/// <summary>The caller's notification state on this server.</summary>
/// <param name="ServerMute">The whole server's mute; null when it is not muted.</param>
/// <param name="Channels">Every text channel the caller can see.</param>
public sealed record NotificationStateResponse(NotificationMute? ServerMute, IReadOnlyList<ChannelNotificationState> Channels);

/// <summary>One read marker as it is now.</summary>
public sealed record ReadMarker(Guid ChannelId, MessagePosition ReadUpTo);

/// <summary>Marks a channel read up to a message.</summary>
public sealed record MarkChannelReadRequest(Guid ChannelId, Guid MessageId);

/// <summary>Sets or clears a mute.</summary>
/// <param name="ScopeId">A channel, or <see cref="NotificationScope.Server"/>.</param>
/// <param name="Mute">The mute to set; null to unmute.</param>
public sealed record SetMuteRequest(Guid ScopeId, NotificationMute? Mute);

/// <summary>A mute as it is after a change.</summary>
/// <param name="ScopeId">A channel, or <see cref="NotificationScope.Server"/>.</param>
/// <param name="Mute">The mute in force; null when it is not muted.</param>
public sealed record MuteChange(Guid ScopeId, NotificationMute? Mute);

/// <summary>Registers this device for pushes.</summary>
public sealed record RegisterPushTargetRequest(PushPlatform? Platform, string GatewayToken, byte[] PayloadKey, string Tag);

/// <summary>To the account's own streams: read markers moved. Data of <see cref="NotificationEventTypes.ReadMarkersUpdated"/>.</summary>
public sealed record ReadMarkersEvent(IReadOnlyList<ReadMarker> Markers);

/// <summary>The names of the events notifications publish.</summary>
public static class NotificationEventTypes
{
    /// <summary>To the account's own streams: read markers moved. Data: <see cref="ReadMarkersEvent"/>.</summary>
    public const string ReadMarkersUpdated = "notifications.read_markers";

    /// <summary>To the account's own streams: a mute was set or cleared. Data: <see cref="MuteChange"/>.</summary>
    public const string MuteUpdated = "notifications.mute";
}
