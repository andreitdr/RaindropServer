namespace RaindropServer.Notifications;

/// <summary>
/// Persistence for read markers, one per account and channel. Implemented once per database module.
/// </summary>
public interface IReadMarkerStore
{
    /// <summary>Every marker the account has, its floor (<see cref="Guid.Empty"/>) included.</summary>
    Task<IReadOnlyList<ReadMarkerRecord>> ListAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Moves a marker forward to <paramref name="marker"/>'s position, creating it if there is none.
    /// A marker never moves back, so one already at or past that position stays where it is.
    /// </summary>
    Task<ReadMarkerChange> AdvanceAsync(ReadMarkerRecord marker, CancellationToken cancellationToken);

    /// <summary>Removes every marker in a channel, for when the channel is deleted.</summary>
    Task DeleteChannelAsync(Guid channelId, CancellationToken cancellationToken);

    /// <summary>Removes every marker an account has, for when it leaves.</summary>
    Task DeleteUserAsync(Guid userId, CancellationToken cancellationToken);
}

/// <summary>What <see cref="IReadMarkerStore.AdvanceAsync"/> found and left.</summary>
/// <param name="Previous">The marker before, or null when there was none.</param>
/// <param name="Current">The marker now.</param>
public sealed record ReadMarkerChange(ReadMarkerRecord? Previous, ReadMarkerRecord Current)
{
    /// <summary>Whether the marker moved (or was created).</summary>
    public bool Moved => Previous is null || Previous.Position < Current.Position;
}

/// <summary>Persistence for accounts' mutes. Implemented once per database module.</summary>
public interface INotificationMuteStore
{
    /// <summary>Every mute the account has set, ended ones included.</summary>
    Task<IReadOnlyList<NotificationMuteRecord>> ListAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>Sets or replaces the account's mute on that scope.</summary>
    Task SetAsync(NotificationMuteRecord mute, CancellationToken cancellationToken);

    /// <summary>Removes the account's mute on that scope, if any.</summary>
    Task RemoveAsync(Guid userId, Guid scopeId, CancellationToken cancellationToken);

    /// <summary>Removes every mute on a channel, for when the channel is deleted.</summary>
    Task DeleteScopeAsync(Guid scopeId, CancellationToken cancellationToken);

    /// <summary>Removes every mute an account has, for when it leaves.</summary>
    Task DeleteUserAsync(Guid userId, CancellationToken cancellationToken);
}

/// <summary>Persistence for devices' push targets, one per device. Implemented once per database module.</summary>
public interface IPushTargetStore
{
    /// <summary>Every target on this server.</summary>
    Task<IReadOnlyList<PushTargetRecord>> ListAsync(CancellationToken cancellationToken);

    /// <summary>The account's targets.</summary>
    Task<IReadOnlyList<PushTargetRecord>> ListAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>Sets or replaces the device's target.</summary>
    Task SetAsync(PushTargetRecord target, CancellationToken cancellationToken);

    /// <summary>Removes the device's target, if any.</summary>
    Task RemoveAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken);

    /// <summary>Removes every target an account has, for when it leaves.</summary>
    Task DeleteUserAsync(Guid userId, CancellationToken cancellationToken);
}
