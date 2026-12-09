namespace RaindropServer.Channels;

/// <summary>
/// A channel on this server, as persisted by an <see cref="IChannelStore"/>. Everything here is
/// common to every kind of channel; what a channel holds — messages, a call — belongs to the module
/// for its <see cref="Type"/> and is stored separately.
/// </summary>
public sealed record ChannelRecord
{
    /// <summary>The server-generated id for this channel.</summary>
    public required Guid ChannelId { get; init; }

    /// <summary>Which kind of channel this is, and therefore which module owns its contents.</summary>
    public required ChannelType Type { get; init; }

    /// <summary>The channel name as its creator typed it, e.g. "general-chat".</summary>
    public required string Name { get; init; }

    /// <summary>The lower-cased name the uniqueness constraint is applied to.</summary>
    public required string NameNormalized { get; init; }

    /// <summary>
    /// The UUID of the member who created the channel. A record of who made it, nothing more: creating
    /// a channel grants no permissions in it that the creator's roles do not.
    /// </summary>
    public required Guid CreatedBy { get; init; }

    /// <summary>When the channel was created.</summary>
    public required DateTime CreatedAtUtc { get; init; }

    /// <summary>
    /// Its place among the channels of its category (or of those in none), lowest first; ties go by name.
    /// Changed only by <see cref="IChannelLayoutStore.ArrangeAsync"/>.
    /// </summary>
    public int Position { get; init; }

    /// <summary>The category it is in, or null for none. Changed only through <see cref="IChannelLayoutStore"/>.</summary>
    public Guid? CategoryId { get; init; }

    /// <summary>What the channel is about, or null for nothing said. Readable by the server, like the name.</summary>
    public string? Topic { get; init; }
}
