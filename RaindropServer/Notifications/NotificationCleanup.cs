using RaindropServer.Channels.Text;
using RaindropServer.E2ee;
using RaindropServer.Events;
using RaindropServer.Users;

namespace RaindropServer.Notifications;

/// <summary>
/// Keeps notification state in step with the rest of the server: an author's own marker follows what
/// they post, and markers, mutes and push targets go when the channel, the account or the device they
/// belong to does.
/// </summary>
public sealed class NotificationCleanup :
    IServerEventHandler<ChannelMessage>,
    IServerEventHandler<ChannelDeletedEvent>,
    IServerEventHandler<MemberEvent>,
    IDeviceListener
{
    private readonly NotificationService _notifications;
    private readonly IReadMarkerStore _markers;
    private readonly INotificationMuteStore _mutes;
    private readonly IPushTargetStore _targets;

    public NotificationCleanup(
        NotificationService notifications, IReadMarkerStore markers, INotificationMuteStore mutes, IPushTargetStore targets)
    {
        _notifications = notifications;
        _markers = markers;
        _mutes = mutes;
        _targets = targets;
    }

    /// <inheritdoc />
    public Task HandleAsync(ServerEvent<ChannelMessage> serverEvent, CancellationToken cancellationToken) =>
        serverEvent.Type == ServerEventTypes.MessageCreated
            ? _notifications.OnMessageSentAsync(serverEvent.Data, cancellationToken)
            : Task.CompletedTask;

    /// <inheritdoc />
    public async Task HandleAsync(ServerEvent<ChannelDeletedEvent> serverEvent, CancellationToken cancellationToken)
    {
        await _markers.DeleteChannelAsync(serverEvent.Data.ChannelId, cancellationToken);
        await _mutes.DeleteScopeAsync(serverEvent.Data.ChannelId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task HandleAsync(ServerEvent<MemberEvent> serverEvent, CancellationToken cancellationToken)
    {
        if (serverEvent.Type != ServerEventTypes.MemberLeft)
            return;

        await _markers.DeleteUserAsync(serverEvent.Data.UserId, cancellationToken);
        await _mutes.DeleteUserAsync(serverEvent.Data.UserId, cancellationToken);
        await _targets.DeleteUserAsync(serverEvent.Data.UserId, cancellationToken);
    }

    /// <inheritdoc />
    public Task OnDeviceRevokedAsync(DeviceRecord device, CancellationToken cancellationToken) =>
        _targets.RemoveAsync(device.UserId, device.DeviceId, cancellationToken);

    /// <inheritdoc />
    public Task OnIdentityResetAsync(Guid userId, CancellationToken cancellationToken) =>
        _targets.DeleteUserAsync(userId, cancellationToken);
}

/// <summary>
/// Sets a new account's read floor the moment it registers, so everything posted from then on counts
/// as unread for it even if its client is slow to ask. Accounts older than read markers get theirs
/// the first time they ask instead (<see cref="NotificationService"/>).
/// </summary>
/// <remarks>Depends only on the store, so registration does not pull the notification service in.</remarks>
public sealed class ReadFloorOnRegistration : IRegistrationListener
{
    private readonly IReadMarkerStore _markers;

    public ReadFloorOnRegistration(IReadMarkerStore markers) => _markers = markers;

    /// <inheritdoc />
    public Task OnRegisteredAsync(UserRecord user, CancellationToken cancellationToken) =>
        _markers.AdvanceAsync(
            new ReadMarkerRecord(user.UserId, Guid.Empty, new MessagePosition(user.CreatedAtUtc, null), user.CreatedAtUtc),
            cancellationToken);
}
