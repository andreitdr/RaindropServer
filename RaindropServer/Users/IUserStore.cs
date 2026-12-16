namespace RaindropServer.Users;

/// <summary>
/// Persistence for user records. Implemented once per database driver module — see
/// <see cref="Data.IDatabaseDriver"/> — so a server owner can run Raindrop on whichever
/// database they already have.
/// </summary>
public interface IUserStore
{
    /// <summary>Finds a user by their UUID, or null when the UUID is unknown to this server.</summary>
    Task<UserRecord?> FindByIdAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>Finds a user by their normalized (lower-cased) username, or null when it is unclaimed.</summary>
    Task<UserRecord?> FindByUsernameAsync(string usernameNormalized, CancellationToken cancellationToken);

    /// <summary>Whether the normalized username is already claimed on this server.</summary>
    Task<bool> UsernameExistsAsync(string usernameNormalized, CancellationToken cancellationToken);

    /// <summary>Inserts a brand-new user row.</summary>
    Task InsertAsync(UserRecord user, CancellationToken cancellationToken);

    /// <summary>Overwrites every mutable column of an existing row, matched on <see cref="UserRecord.UserId"/>.</summary>
    Task UpdateAsync(UserRecord user, CancellationToken cancellationToken);

    /// <summary>
    /// Records a login: sets only the last-login time, and only while the row is still
    /// <see cref="UserStatus.Active"/>. Returns whether a row changed. Nothing else is written, so a record
    /// read earlier can never put a stale status or name back.
    /// </summary>
    Task<bool> TryRecordLoginAsync(Guid userId, DateTime loginAtUtc, CancellationToken cancellationToken);

    /// <summary>
    /// Moves a user to <paramref name="status"/> with the given departure and expiry times, only while the
    /// row is still in <paramref name="expected"/>. Returns whether a row changed. The name and the
    /// other columns are not touched.
    /// </summary>
    Task<bool> TryTransitionAsync(
        Guid userId, UserStatus expected, UserStatus status, DateTime? leftAtUtc, DateTime? dataExpiresAtUtc,
        CancellationToken cancellationToken);

    /// <summary>
    /// Every user in one lifecycle state, ordered by normalized username. Asking for
    /// <see cref="UserStatus.Active"/> is what produces the server's roster.
    /// </summary>
    /// <remarks>
    /// Unpaged: a self-hosted server's membership is small enough to send at once, and a roster
    /// sorted by presence cannot be paged by the database anyway, since presence is not a column.
    /// A server large enough to need paging needs presence to live somewhere queryable first.
    /// </remarks>
    Task<IReadOnlyList<UserRecord>> ListByStatusAsync(UserStatus status, CancellationToken cancellationToken);

    /// <summary>How many accounts are in <paramref name="status"/> — what the owner's dashboard shows.</summary>
    /// <remarks>
    /// The default counts the list, so a driver written before this existed still answers; the
    /// relational stores ask the database instead.
    /// </remarks>
    async Task<long> CountByStatusAsync(UserStatus status, CancellationToken cancellationToken) =>
        (await ListByStatusAsync(status, cancellationToken)).Count;

    /// <summary>
    /// Returns users who left with their data preserved and whose retention window has now closed,
    /// so that <see cref="RetentionCleanupService"/> can erase them.
    /// </summary>
    Task<IReadOnlyList<UserRecord>> FindExpiredPreservedAsync(DateTime utcNow, CancellationToken cancellationToken);
}
