namespace RaindropServer.Users;

/// <summary>How a UUID is becoming an active member, for <see cref="IAdmissionPolicy"/>.</summary>
public enum AdmissionKind
{
    /// <summary>An account that does not exist yet, or whose old one was erased.</summary>
    NewAccount,

    /// <summary>An account that left with its data, or was removed, coming back.</summary>
    Returning
}

/// <param name="UserId">The UUID asking to be let in.</param>
/// <param name="Kind">Whether it is new here or coming back.</param>
/// <param name="InviteCode">The invite code it presented, if any.</param>
public sealed record AdmissionRequest(Guid UserId, AdmissionKind Kind, string? InviteCode);

/// <summary>
/// Decides whether a UUID may become an active member — the seam moderation plugs into so that
/// <c>Users/</c> never learns what a ban or an invite is. <see cref="UserService"/> asks every registered
/// policy before an account is created or brought back, and each may refuse by throwing an
/// <see cref="ApiException"/>; none refusing lets it in.
/// </summary>
/// <remarks>
/// Asked after every other check has passed (the username is free, the credentials are right), so a
/// policy that spends something — an invite's use — spends it only on an admission that goes ahead.
/// Register with <c>TryAddEnumerable</c>.
/// </remarks>
public interface IAdmissionPolicy
{
    /// <summary>Refuses <paramref name="request"/> by throwing; returns to let it in.</summary>
    Task AdmitAsync(AdmissionRequest request, CancellationToken cancellationToken);
}
