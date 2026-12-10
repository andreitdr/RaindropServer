namespace RaindropServer.Channels;

// ── Shared shapes ────────────────────────────────────────────────────────────

/// <summary>
/// A channel as a client sees it, whatever kind it is. What you can do in it is answered here too,
/// so a client can grey out the delete button without guessing at the server's rules.
/// </summary>
/// <param name="ChannelId">The server-generated id to pass back on every call about this channel.</param>
/// <param name="Type">The channel type: <c>text</c> or <c>voice</c>.</param>
/// <param name="Name">The channel name, unique on this server.</param>
/// <param name="CreatedBy">The UUID of the member who created it.</param>
/// <param name="CreatedAtUtc">When it was created.</param>
/// <param name="YourPermissions">
/// What the calling member may do here, as <see cref="Roles.PermissionNames"/> values.
/// </param>
/// <param name="Position">Its place in its category; see <see cref="ChannelRecord.Position"/>.</param>
/// <param name="CategoryId">The category it is in, or null.</param>
/// <param name="Topic">What it is about, or null.</param>
/// <param name="ParticipantIds">For a direct channel (type <c>direct</c>), its two members.</param>
/// <param name="DisappearAfterSeconds">How long a message sent here now lasts; null when messages stay.</param>
public record ChannelSummary(
    Guid ChannelId,
    string Type,
    string Name,
    Guid CreatedBy,
    DateTime CreatedAtUtc,
    IReadOnlyList<string> YourPermissions,
    int Position = 0,
    Guid? CategoryId = null,
    string? Topic = null,
    IReadOnlyList<Guid>? ParticipantIds = null,
    int? DisappearAfterSeconds = null);

// ── Requests ─────────────────────────────────────────────────────────────────

/// <param name="Type">The kind of channel to create: <c>text</c> or <c>voice</c>.</param>
/// <param name="Name">The name to claim; must be unused on this server.</param>
public record CreateChannelRequest(string Type, string Name);

/// <param name="ChannelId">The channel being asked about.</param>
public record ChannelRequest(Guid ChannelId);

/// <param name="ChannelId">The channel to rename.</param>
/// <param name="Name">The new name; must be unused on this server.</param>
public record RenameChannelRequest(Guid ChannelId, string Name);

// ── Responses ────────────────────────────────────────────────────────────────

/// <param name="Channels">
/// Every channel the caller may see: those in no category first, then each category's in the categories'
/// order; within each, by position, then name.
/// </param>
/// <param name="Categories">Every category, in order.</param>
public record ChannelListResponse(
    IReadOnlyList<ChannelSummary> Channels, IReadOnlyList<ChannelCategoryRecord>? Categories = null);

/// <param name="ChannelId">The channel that was deleted.</param>
/// <param name="Message">A human-readable summary of what went with it.</param>
public record ChannelDeletedResponse(Guid ChannelId, string Message);
