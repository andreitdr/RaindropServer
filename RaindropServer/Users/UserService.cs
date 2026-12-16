using RaindropServer.Events;

namespace RaindropServer.Users;

/// <summary>
/// The whole user lifecycle on one server: claiming a username, logging in and out, changing
/// credentials, and leaving — with or without keeping your data. Every rule lives here, so the
/// services serving it stay thin and the database driver stays dumb.
/// </summary>
public sealed class UserService
{
    private readonly IUserStore _store;
    private readonly ISessionStore _sessions;
    private readonly UserOptions _options;
    private readonly IEventPublisher _events;
    private readonly IReadOnlyList<IRegistrationListener> _listeners;
    private readonly IReadOnlyList<ISessionListener> _sessionListeners;
    private readonly IReadOnlyList<ILeaveGuard> _leaveGuards;
    private readonly IReadOnlyList<IAdmissionPolicy> _admission;
    private readonly IReadOnlyList<IErasureListener> _erasure;
    private readonly TimeProvider _time;

    public UserService(
        IUserStore store,
        ISessionStore sessions,
        UserOptions options,
        IEventPublisher events,
        IEnumerable<IRegistrationListener>? listeners = null,
        IEnumerable<ISessionListener>? sessionListeners = null,
        TimeProvider? time = null,
        IEnumerable<ILeaveGuard>? leaveGuards = null,
        IEnumerable<IAdmissionPolicy>? admission = null,
        IEnumerable<IErasureListener>? erasure = null)
    {
        _store = store;
        _sessions = sessions;
        _options = options;
        _events = events;
        _listeners = listeners?.ToList() ?? [];
        _sessionListeners = sessionListeners?.ToList() ?? [];
        _leaveGuards = leaveGuards?.ToList() ?? [];
        _admission = admission?.ToList() ?? [];
        _erasure = erasure?.ToList() ?? [];
        _time = time ?? TimeProvider.System;
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    // ── Discovery: what should the client show for this UUID? ─────────────────

    /// <summary>
    /// Reports what a UUID means to this server so a freshly connected client knows whether to ask
    /// for a new username, or to sign in (which rejoins a preserved account).
    /// </summary>
    public async Task<UserStateResponse> GetStateAsync(Guid userId, CancellationToken cancellationToken)
    {
        RequireUserId(userId);

        var user = await _store.FindByIdAsync(userId, cancellationToken);

        if (user is null)
            return new UserStateResponse(userId, StateNames.Unregistered, null, null);

        return new UserStateResponse(userId, StateNames.Of(user.Status), user.Username, user.DataExpiresAtUtc);
    }

    /// <summary>Checks whether a username can be claimed, applying the same rules registration will.</summary>
    public async Task<UsernameAvailabilityResponse> CheckUsernameAsync(string? username, CancellationToken cancellationToken)
    {
        string validated;
        try
        {
            validated = UsernamePolicy.Validate(username);
        }
        catch (ApiException ex)
        {
            return new UsernameAvailabilityResponse(username?.Trim() ?? string.Empty, false, ex.Message);
        }

        var taken = await _store.UsernameExistsAsync(UsernamePolicy.Normalize(validated), cancellationToken);

        return new UsernameAvailabilityResponse(
            validated,
            !taken,
            taken ? "That username is already taken on this server." : null);
    }

    /// <summary>Returns what other members may see about a UUID, e.g. when rendering its messages.</summary>
    public async Task<PublicUserProfile> LookupAsync(Guid userId, CancellationToken cancellationToken)
    {
        RequireUserId(userId);

        var user = await _store.FindByIdAsync(userId, cancellationToken);

        if (user is null)
            return new PublicUserProfile(userId, null, StateNames.Unregistered);

        return new PublicUserProfile(userId, user.Username, StateNames.Of(user.Status));
    }

    // ── Signing in with a device key ─────────────────────────────────────────
    //
    // The calls below are the account half of signing in. There are no passwords: they prove nothing
    // themselves, and E2ee.DeviceAuthService has already verified a device's signature and certificate
    // before it calls any of them.

    /// <summary>
    /// Creates an account: whoever holds a device key the account's identity key certified is its owner.
    /// A UUID whose account was erased may register again from scratch — the tombstone row is reused, so
    /// its messages keep pointing at a real membership.
    /// </summary>
    public async Task<UserRecord> RegisterForDeviceAsync(
        Guid userId, string? username, CancellationToken cancellationToken, string? inviteCode = null)
    {
        RequireUserId(userId);
        var validated = UsernamePolicy.Validate(username);

        var existing = await _store.FindByIdAsync(userId, cancellationToken);
        if (existing is { Status: UserStatus.Active or UserStatus.LeftDataPreserved or UserStatus.Removed })
            throw ApiException.Conflict("already_registered", "This UUID already has an account on this server.");

        var normalized = UsernamePolicy.Normalize(validated);
        await RequireUsernameFreeAsync(normalized, cancellationToken);
        await AdmitAsync(userId, AdmissionKind.NewAccount, inviteCode, cancellationToken);

        var now = UtcNow;
        var user = new UserRecord
        {
            UserId = userId,
            Username = validated,
            UsernameNormalized = normalized,
            Status = UserStatus.Active,
            CreatedAtUtc = now,
            LastLoginAtUtc = now
        };

        if (existing is null)
            await _store.InsertAsync(user, cancellationToken);
        else
            await _store.UpdateAsync(user, cancellationToken);

        await AnnounceRegistrationAsync(user, cancellationToken);
        await _events.PublishAsync(ServerEventTypes.MemberJoined, new MemberEvent(user.UserId, user.Username));
        return user;
    }

    /// <summary>
    /// Brings back an account that left with its data preserved, or whose removal has ended, for a
    /// device that proved it is the owner's. A removal still in force is refused (<see cref="IAdmissionPolicy"/>).
    /// </summary>
    public async Task<UserRecord> RejoinForDeviceAsync(UserRecord user, CancellationToken cancellationToken)
    {
        if (user.Status is not (UserStatus.LeftDataPreserved or UserStatus.Removed))
            return user;

        await AdmitAsync(user.UserId, AdmissionKind.Returning, null, cancellationToken);

        // Only while the row is still as it was read: a removal, erasure or another rejoin in between
        // is not written over, and the sign-in is refused as it would be had it come after.
        if (!await _store.TryTransitionAsync(
                user.UserId, user.Status, UserStatus.Active, null, null, cancellationToken))
            throw await SignInRefusedAsync(user.UserId, cancellationToken);

        // A ban that landed after the check above leaves an already-removed row as it is, so ask again
        // and, if the door is now shut, put the row back.
        try
        {
            await AdmitAsync(user.UserId, AdmissionKind.Returning, null, cancellationToken);
        }
        catch
        {
            await _store.TryTransitionAsync(
                user.UserId, UserStatus.Active, user.Status, user.LeftAtUtc, user.DataExpiresAtUtc, CancellationToken.None);
            throw;
        }

        var rejoined = user with { Status = UserStatus.Active, LeftAtUtc = null, DataExpiresAtUtc = null };
        await _events.PublishAsync(ServerEventTypes.MemberJoined, new MemberEvent(rejoined.UserId, rejoined.Username));
        return rejoined;
    }

    /// <summary>
    /// Refuses, as <see cref="RejoinForDeviceAsync"/> would, an account that may not come back yet —
    /// asked before anything is added to it, so a removed member cannot even register a new device.
    /// </summary>
    public Task CheckReturningAsync(Guid userId, CancellationToken cancellationToken) =>
        AdmitAsync(userId, AdmissionKind.Returning, null, cancellationToken);

    /// <summary>Opens a session that is bound to <paramref name="deviceId"/> from the start.</summary>
    public async Task<SessionResponse> OpenDeviceSessionAsync(UserRecord user, Guid deviceId, CancellationToken cancellationToken)
    {
        // Only the login time is written, and only while the account is still active: the row read at the
        // start of signing in may be stale by now (removed, left or erased), and writing it back whole
        // would bring the member back.
        var loginAt = UtcNow;
        if (!await _store.TryRecordLoginAsync(user.UserId, loginAt, cancellationToken))
            throw await SignInRefusedAsync(user.UserId, cancellationToken);

        var loggedIn = user with { LastLoginAtUtc = loginAt };

        var session = _sessions.Create(loggedIn.UserId, loggedIn.Username!);
        if (!_sessions.BindDevice(session.Token, deviceId))
        {
            _sessions.Remove(session.Token);
            throw ApiException.Unauthorized("invalid_session", "The session could not be opened. Try again.");
        }

        // What is left of the race: a removal between the write above and the session existing. One that
        // runs after the session exists ends it itself (ModerationService), so look once more.
        if (await _store.FindByIdAsync(loggedIn.UserId, CancellationToken.None) is not { Status: UserStatus.Active })
        {
            _sessions.Remove(session.Token);
            throw await SignInRefusedAsync(loggedIn.UserId, CancellationToken.None);
        }

        await AnnounceSessionsChangedAsync(loggedIn.UserId, cancellationToken);
        return new SessionResponse(ToProfile(loggedIn), session.Token, session.ExpiresAtUtc);
    }

    /// <summary>Ends this one session. Other devices logged in as the same user stay logged in.</summary>
    public async Task<MessageResponse> LogoutAsync(UserSession session, CancellationToken cancellationToken)
    {
        _sessions.Remove(session.Token);
        await AnnounceSessionsChangedAsync(session.UserId, cancellationToken);

        return new MessageResponse("Logged out.");
    }

    // ── Managing the account ─────────────────────────────────────────────────

    /// <summary>Returns the caller's own account.</summary>
    public async Task<UserProfile> GetProfileAsync(UserSession session, CancellationToken cancellationToken)
        => ToProfile(await RequireActiveAsync(session, cancellationToken));

    /// <summary>Claims a different username, subject to the same uniqueness rule as registration.</summary>
    public async Task<UserProfile> ChangeUsernameAsync(
        UserSession session, ChangeUsernameRequest request, CancellationToken cancellationToken)
    {
        var user = await RequireActiveAsync(session, cancellationToken);
        var username = UsernamePolicy.Validate(request.Username);
        var normalized = UsernamePolicy.Normalize(username);

        // Re-casing your own name is not a claim on a new one, so skip the uniqueness check for it.
        if (!string.Equals(normalized, user.UsernameNormalized, StringComparison.Ordinal))
            await RequireUsernameFreeAsync(normalized, cancellationToken);

        var updated = user with { Username = username, UsernameNormalized = normalized };
        await _store.UpdateAsync(updated, cancellationToken);

        _sessions.RenameUser(user.UserId, username);
        await _events.PublishAsync(ServerEventTypes.MemberRenamed, new MemberEvent(updated.UserId, updated.Username));

        return ToProfile(updated);
    }

    // ── Leaving ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Leaves the server for good. With <see cref="LeaveRequest.PreserveData"/> the username
    /// is held — and the username stays reserved — until the retention window closes, at
    /// which point <see cref="RetentionCleanupService"/> erases them. Without it, they are erased on
    /// the spot. Either way the UUID row survives, because messages are linked to the UUID.
    /// </summary>
    public async Task<LeaveResponse> LeaveAsync(
        UserSession session, LeaveRequest request, CancellationToken cancellationToken)
    {
        var user = await RequireActiveAsync(session, cancellationToken);

        // What confirms it is the session being bound to one of the owner's devices, which a stolen token
        // alone is not. Every session a client can open is, so this is defence in depth.
        if (session.DeviceId is null)
            throw ApiException.Forbidden("device_required",
                "Leaving the server has to be confirmed from one of your devices.");

        // Asked before anything is written: a guard that refuses leaves the account exactly as it was.
        foreach (var guard in _leaveGuards)
            await guard.CheckLeaveAsync(user, request.PreserveData, cancellationToken);

        var now = UtcNow;
        UserRecord left;
        LeaveResponse response;

        if (request.PreserveData)
        {
            var expiresAt = now + _options.DataRetentionAfterLeaving;
            left = user with
            {
                Status = UserStatus.LeftDataPreserved,
                LeftAtUtc = now,
                DataExpiresAtUtc = expiresAt
            };

            response = new LeaveResponse(StateNames.LeftPreserved, expiresAt,
                $"You have left the server. Your username is kept until {expiresAt:u} " +
                "so you can rejoin, and are deleted automatically after that.");
        }
        else
        {
            left = user.AsErased(now);

            response = new LeaveResponse(StateNames.Erased, null,
                "You have left the server and your username has been deleted. " +
                "Messages you sent remain, linked to your UUID.");
        }

        await _store.UpdateAsync(left, cancellationToken);
        _sessions.RemoveAllForUser(user.UserId);

        await AnnounceSessionsChangedAsync(user.UserId, cancellationToken);
        if (left.Status == UserStatus.Erased)
            await AnnounceErasureAsync(_erasure, left.UserId, cancellationToken);
        await _events.PublishAsync(ServerEventTypes.MemberLeft, new MemberEvent(left.UserId, left.Username, MemberLeftReasons.Left));

        return response;
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>
    /// The refusal for a sign-in that found the account no longer in the state it was read in: what a
    /// sign-in made now would answer, the admission policies' own refusal (banned, and so on) first.
    /// </summary>
    private async Task<ApiException> SignInRefusedAsync(Guid userId, CancellationToken cancellationToken)
    {
        var current = await _store.FindByIdAsync(userId, cancellationToken);
        if (current is { Status: UserStatus.LeftDataPreserved or UserStatus.Removed or UserStatus.Active })
            await AdmitAsync(userId, AdmissionKind.Returning, null, cancellationToken);

        return ApiException.Unauthorized("invalid_credentials", "This device could not be signed in to that account.");
    }

    /// <summary>Asks every <see cref="IAdmissionPolicy"/>; any of them may refuse by throwing.</summary>
    private async Task AdmitAsync(Guid userId, AdmissionKind kind, string? inviteCode, CancellationToken cancellationToken)
    {
        var request = new AdmissionRequest(userId, kind, string.IsNullOrWhiteSpace(inviteCode) ? null : inviteCode);
        foreach (var policy in _admission)
            await policy.AdmitAsync(request, cancellationToken);
    }

    /// <summary>
    /// Tells everything that wanted to know about a new member — the roles subsystem, which may hand
    /// this UUID the owner role. A listener that fails is reported and stepped over: the account row
    /// is already written, so refusing the session now would leave the client unable to log in to a
    /// server it has just joined.
    /// </summary>
    private async Task AnnounceRegistrationAsync(UserRecord user, CancellationToken cancellationToken)
    {
        foreach (var listener in _listeners)
        {
            try
            {
                await listener.OnRegisteredAsync(user, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine(
                    $"[raindrop] {listener.GetType().Name} failed for new member {user.UserId}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Tells everything that follows sessions — presence, the event stream — that this member's have
    /// changed. Stepped over on failure for the same reason registration listeners are: the change
    /// has already been made.
    /// </summary>
    private async Task AnnounceSessionsChangedAsync(Guid userId, CancellationToken cancellationToken)
    {
        foreach (var listener in _sessionListeners)
        {
            try
            {
                await listener.OnSessionsChangedAsync(userId, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine(
                    $"[raindrop] {listener.GetType().Name} failed for member {userId}: {ex.Message}");
            }
        }
    }

    private async Task<SessionResponse> OpenSessionAsync(UserRecord user, CancellationToken cancellationToken)
    {
        var session = _sessions.Create(user.UserId, user.Username!);
        await AnnounceSessionsChangedAsync(user.UserId, cancellationToken);

        return new SessionResponse(ToProfile(user), session.Token, session.ExpiresAtUtc);
    }

    /// <summary>
    /// Re-reads the session's user on every authenticated call, so an account that left or was erased
    /// in another session cannot keep acting through a token that is still in memory.
    /// </summary>
    private async Task<UserRecord> RequireActiveAsync(UserSession session, CancellationToken cancellationToken)
    {
        var user = await _store.FindByIdAsync(session.UserId, cancellationToken);

        if (user is null || user.Status != UserStatus.Active)
        {
            _sessions.RemoveAllForUser(session.UserId);
            await AnnounceSessionsChangedAsync(session.UserId, cancellationToken);
            throw ApiException.Unauthorized("invalid_session", "This account is no longer a member of the server.");
        }

        return user;
    }

    private async Task RequireUsernameFreeAsync(string normalized, CancellationToken cancellationToken)
    {
        if (await _store.UsernameExistsAsync(normalized, cancellationToken))
            throw ApiException.Conflict("username_taken", "That username is already taken on this server.");
    }

    private static void RequireUserId(Guid userId)
    {
        if (userId == Guid.Empty)
            throw ApiException.BadRequest("invalid_user_id", "A non-empty UUID is required.");
    }

    /// <summary>
    /// Tells everything holding data about a member that their account was just erased. Stepped over on
    /// failure, as the registration listeners are: the account is erased already.
    /// </summary>
    internal static async Task AnnounceErasureAsync(
        IReadOnlyList<IErasureListener> listeners, Guid userId, CancellationToken cancellationToken)
    {
        foreach (var listener in listeners)
        {
            try
            {
                await listener.OnErasedAsync(userId, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine(
                    $"[raindrop] {listener.GetType().Name} failed for erased member {userId}: {ex.Message}");
            }
        }
    }

    private static UserProfile ToProfile(UserRecord user) => new(
        user.UserId,
        user.Username ?? string.Empty,
        StateNames.Of(user.Status),
        user.CreatedAtUtc,
        user.LastLoginAtUtc);
}

/// <summary>The wire names for <see cref="UserStatus"/>, plus the state a UUID has before it registers.</summary>
public static class StateNames
{
    public const string Unregistered = "unregistered";
    public const string Active = "active";
    public const string LeftPreserved = "left_preserved";
    public const string Erased = "erased";
    public const string Removed = "removed";

    public static string Of(UserStatus status) => status switch
    {
        UserStatus.Active => Active,
        UserStatus.LeftDataPreserved => LeftPreserved,
        UserStatus.Erased => Erased,
        UserStatus.Removed => Removed,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "Unknown user status.")
    };
}
