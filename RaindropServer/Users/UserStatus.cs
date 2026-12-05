namespace RaindropServer.Users;

/// <summary>The lifecycle state of a user's membership on this server.</summary>
public enum UserStatus
{
    /// <summary>A member of the server, able to log in.</summary>
    Active = 0,

    /// <summary>
    /// The user left the server but opted in to having their data preserved so they can rejoin later.
    /// Username and password are kept until <see cref="UserRecord.DataExpiresAtUtc"/>, then erased.
    /// </summary>
    LeftDataPreserved = 1,

    /// <summary>
    /// The user left and asked for their data to be deleted. Username and password are gone; only the
    /// UUID remains as a tombstone so that messages — which are linked to the UUID — stay intact.
    /// The same UUID may register again from scratch.
    /// </summary>
    Erased = 2,

    /// <summary>
    /// A moderator removed them — kicked for a while, or banned. Like <see cref="LeftDataPreserved"/>
    /// the account keeps its username and data, with no expiry; the removal itself lives in the ban
    /// list, which decides when they may come back (<see cref="IAdmissionPolicy"/>).
    /// </summary>
    Removed = 3
}
