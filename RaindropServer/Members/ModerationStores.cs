namespace RaindropServer.Members;

/// <summary>How a member was removed from the server.</summary>
public enum RemovalKind
{
    /// <summary>Out until a time the moderator chose.</summary>
    Kick = 1,

    /// <summary>Out until somebody lifts it.</summary>
    Ban = 2
}

/// <summary>A kick or a ban, as stored. One per account: removing somebody again replaces it.</summary>
/// <param name="UserId">The member removed.</param>
/// <param name="Kind">A kick or a ban.</param>
/// <param name="UntilUtc">When a kick ends; null for a ban.</param>
/// <param name="Reason">Why, for the moderators who read the list.</param>
/// <param name="RemovedBy">Who removed them; null for the server's owner at the console or the dashboard.</param>
/// <param name="RemovedAtUtc">When.</param>
public sealed record ServerBanRecord(
    Guid UserId, RemovalKind Kind, DateTime? UntilUtc, string? Reason, Guid? RemovedBy, DateTime RemovedAtUtc)
{
    /// <summary>Whether it still keeps the member out at <paramref name="now"/>.</summary>
    public bool InForceAt(DateTime now) => UntilUtc is not { } until || until > now;
}

/// <summary>The server's list of removed members (<c>raindrop_server_bans</c>).</summary>
public interface IServerBanStore
{
    /// <summary>The removal on record for <paramref name="userId"/>, in force or not, or null.</summary>
    Task<ServerBanRecord?> FindAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>Records <paramref name="ban"/>, replacing whatever removal the account had.</summary>
    Task PutAsync(ServerBanRecord ban, CancellationToken cancellationToken);

    /// <summary>Deletes the account's removal; false when there was none.</summary>
    Task<bool> DeleteAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>Every removal on record, newest first.</summary>
    Task<IReadOnlyList<ServerBanRecord>> ListAsync(CancellationToken cancellationToken);
}

/// <summary>
/// An invite, as stored. The code itself is never kept — only <see cref="CodeHash"/>, so a copy of the
/// database lets nobody in.
/// </summary>
/// <param name="InviteId">The invite's id, what it is listed and revoked by.</param>
/// <param name="CodeHash">SHA-256 of the normalised code, lower-case hex.</param>
/// <param name="CreatedBy">Who made it; null for the server's owner at the console or the dashboard.</param>
/// <param name="CreatedAtUtc">When.</param>
/// <param name="ExpiresAtUtc">When it stops working; null for never.</param>
/// <param name="MaxUses">How many may join with it; null for any number.</param>
/// <param name="Uses">How many have.</param>
/// <param name="RevokedAtUtc">When it was withdrawn, if it was.</param>
public sealed record InviteRecord(
    Guid InviteId, string CodeHash, Guid? CreatedBy, DateTime CreatedAtUtc, DateTime? ExpiresAtUtc,
    int? MaxUses, int Uses, DateTime? RevokedAtUtc)
{
    /// <summary>Whether somebody could still join with it at <paramref name="now"/>.</summary>
    public bool UsableAt(DateTime now) =>
        RevokedAtUtc is null
        && (ExpiresAtUtc is not { } expires || expires > now)
        && (MaxUses is not { } max || Uses < max);
}

/// <summary>The server's invites (<c>raindrop_invites</c>) and who joined with each (<c>raindrop_invite_uses</c>).</summary>
public interface IInviteStore
{
    Task InsertAsync(InviteRecord invite, CancellationToken cancellationToken);

    Task<InviteRecord?> FindAsync(Guid inviteId, CancellationToken cancellationToken);

    /// <summary>Every invite, newest first; the caller filters out what can no longer be used.</summary>
    Task<IReadOnlyList<InviteRecord>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Withdraws an invite that is not already withdrawn; false when there was nothing to withdraw.</summary>
    Task<bool> RevokeAsync(Guid inviteId, DateTime nowUtc, CancellationToken cancellationToken);

    /// <summary>
    /// Spends one use of the invite whose code hashes to <paramref name="codeHash"/> on
    /// <paramref name="userId"/>, in one step that two people racing for the last use cannot both win.
    /// Returns the invite's id, or null when no usable invite has that code.
    /// </summary>
    Task<Guid?> TryUseAsync(string codeHash, Guid userId, DateTime nowUtc, CancellationToken cancellationToken);
}
