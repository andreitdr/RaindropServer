using RaindropServer.Events;
using RaindropServer.Users;

namespace RaindropServer.Members;

/// <summary>A member's profile, sealed on their device: the server cannot read it.</summary>
/// <param name="UserId">Whose it is.</param>
/// <param name="SealedProfile">The blob, under the member's own profile key.</param>
/// <param name="UpdatedAt">When it was set, UTC.</param>
public sealed record MemberProfileRecord(Guid UserId, byte[] SealedProfile, DateTime UpdatedAt);

/// <param name="UserId">The member whose profile changed.</param>
/// <param name="UpdatedAt">When it was set; null when it was removed.</param>
public sealed record MemberProfileEvent(Guid UserId, DateTime? UpdatedAt);

/// <summary>Where members' sealed profiles are kept (schema migration 7).</summary>
public interface IMemberProfileStore
{
    /// <summary>Stores a profile, replacing the member's previous one.</summary>
    Task PutAsync(MemberProfileRecord profile, CancellationToken cancellationToken);

    /// <summary>Removes a member's profile. Returns whether there was one.</summary>
    Task<bool> DeleteAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>The profiles of those of <paramref name="userIds"/> who have one.</summary>
    Task<IReadOnlyList<MemberProfileRecord>> FindAsync(IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken);

    /// <summary>When each member with a profile last set it, without the profiles themselves.</summary>
    Task<IReadOnlyDictionary<Guid, DateTime>> ListUpdatedAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Members' profiles: a picture and a line about themselves, sealed on the member's device under a key
/// that reaches others only inside their encrypted messages. The server keeps the blob and tells every
/// member when it changes; it learns that a member has a profile, its size and when it changed, never
/// what it holds.
/// </summary>
public sealed class MemberProfileService
{
    /// <summary>A member set or removed their profile. Data: <see cref="MemberProfileEvent"/>.</summary>
    public const string ProfileUpdated = "member.profile";

    /// <summary>The largest sealed profile the server keeps.</summary>
    public const int MaximumBytes = 64 * 1024;

    /// <summary>The most profiles one request may ask for, so the answer fits in one gRPC message.</summary>
    public const int MaximumPerRequest = 12;

    private readonly IUserStore _users;
    private readonly IMemberProfileStore _profiles;
    private readonly IEventPublisher _events;
    private readonly TimeProvider _time;

    public MemberProfileService(
        IUserStore users, IMemberProfileStore profiles, IEventPublisher events, TimeProvider? time = null)
    {
        _users = users;
        _profiles = profiles;
        _events = events;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>
    /// Stores the caller's sealed profile, or removes it when <paramref name="sealedProfile"/> is empty.
    /// Returns when it was stored, or null when it was removed.
    /// </summary>
    public async Task<DateTime?> SetAsync(UserSession session, byte[] sealedProfile, CancellationToken cancellationToken)
    {
        await RequireMemberAsync(session, cancellationToken);

        if (sealedProfile.Length > MaximumBytes)
            throw ApiException.BadRequest("profile_too_large",
                $"A profile can be at most {MaximumBytes / 1024} KiB. Use a smaller picture.");

        if (sealedProfile.Length == 0)
        {
            if (await _profiles.DeleteAsync(session.UserId, cancellationToken))
                await _events.PublishAsync(ProfileUpdated, new MemberProfileEvent(session.UserId, null));
            return null;
        }

        // Whole milliseconds, so the time a client compares with is the time every database gives back.
        var now = _time.GetUtcNow().UtcDateTime;
        var at = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
        await _profiles.PutAsync(new MemberProfileRecord(session.UserId, sealedProfile, at), cancellationToken);
        await _events.PublishAsync(ProfileUpdated, new MemberProfileEvent(session.UserId, at));
        return at;
    }

    /// <summary>The sealed profiles of those of <paramref name="userIds"/> who are members and have one.</summary>
    public async Task<IReadOnlyList<MemberProfileRecord>> GetAsync(
        UserSession session, IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken)
    {
        await RequireMemberAsync(session, cancellationToken);

        var wanted = userIds.Distinct().ToList();
        if (wanted.Count > MaximumPerRequest)
            throw ApiException.BadRequest("too_many_profiles",
                $"Ask for at most {MaximumPerRequest} profiles at a time.");
        if (wanted.Count == 0)
            return [];

        var profiles = await _profiles.FindAsync(wanted, cancellationToken);
        var result = new List<MemberProfileRecord>(profiles.Count);
        foreach (var profile in profiles)
        {
            // Somebody who left keeps theirs for a return, but it is not shown while they are away.
            if (await _users.FindByIdAsync(profile.UserId, cancellationToken) is { Status: UserStatus.Active })
                result.Add(profile);
        }
        return result;
    }

    /// <summary>Removes a member's profile, as erasing their account does.</summary>
    public async Task EraseAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (await _profiles.DeleteAsync(userId, cancellationToken))
            await _events.PublishAsync(ProfileUpdated, new MemberProfileEvent(userId, null));
    }

    private async Task RequireMemberAsync(UserSession session, CancellationToken cancellationToken)
    {
        var caller = await _users.FindByIdAsync(session.UserId, cancellationToken);
        if (caller is null || caller.Status != UserStatus.Active)
            throw ApiException.Unauthorized("invalid_session", "This account is no longer a member of the server.");
    }
}

/// <summary>Removes a member's profile when their account is erased.</summary>
public sealed class ErasedMemberProfileCleanup : IServerEventHandler<MemberEvent>
{
    private readonly MemberProfileService _profiles;
    private readonly IUserStore _users;

    public ErasedMemberProfileCleanup(MemberProfileService profiles, IUserStore users)
    {
        _profiles = profiles;
        _users = users;
    }

    public async Task HandleAsync(ServerEvent<MemberEvent> serverEvent, CancellationToken cancellationToken)
    {
        if (serverEvent.Type != ServerEventTypes.MemberLeft)
            return;

        // One who left preserving their data keeps their profile for a possible return.
        var user = await _users.FindByIdAsync(serverEvent.Data.UserId, cancellationToken);
        if (user is null || user.Status == UserStatus.Erased)
            await _profiles.EraseAsync(serverEvent.Data.UserId, cancellationToken);
    }
}
