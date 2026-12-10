namespace RaindropServer.Channels;

/// <summary>
/// Persistence for channels themselves. Like <see cref="Users.IUserStore"/> this is implemented once
/// per database module; what lives inside a channel is stored by that channel type's own module.
/// </summary>
public interface IChannelStore
{
    /// <summary>Finds a channel by its id, or null when no such channel exists here.</summary>
    Task<ChannelRecord?> FindByIdAsync(Guid channelId, CancellationToken cancellationToken);

    /// <summary>Finds a channel by its normalized (lower-cased) name, or null when the name is unclaimed.</summary>
    Task<ChannelRecord?> FindByNameAsync(string nameNormalized, CancellationToken cancellationToken);

    /// <summary>
    /// Every channel on this server, ordered by position, then name. Filtering by who may see them is the
    /// caller's job.
    /// </summary>
    Task<IReadOnlyList<ChannelRecord>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Inserts a brand-new channel row.</summary>
    Task InsertAsync(ChannelRecord channel, CancellationToken cancellationToken);

    /// <summary>
    /// Overwrites the name and topic of an existing row, matched on <see cref="ChannelRecord.ChannelId"/>. Where
    /// a channel sits is left alone: that is <see cref="IChannelLayoutStore.ArrangeAsync"/>'s, so a rename
    /// cannot put back a place somebody has just changed.
    /// </summary>
    Task UpdateAsync(ChannelRecord channel, CancellationToken cancellationToken);

    /// <summary>
    /// Removes the channel row. The contents are removed first, by the module for the channel's type
    /// — see <see cref="IChannelModule.DeleteContentsAsync"/>.
    /// </summary>
    Task DeleteAsync(Guid channelId, CancellationToken cancellationToken);

    /// <summary>
    /// Sets how long a channel's messages last from now on (schema migration 9), or clears it with null. Returns
    /// whether the channel exists. A store written before disappearing messages refuses.
    /// </summary>
    Task<bool> SetDisappearAfterAsync(Guid channelId, int? seconds, CancellationToken cancellationToken) =>
        throw new NotSupportedException($"{GetType().Name} cannot make messages disappear.");
}
