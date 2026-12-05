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
    private readonly IPasswordHasher _hasher;
    private readonly ISessionStore _sessions;
    private readonly UserOptions _options;
    private readonly IEventPublisher _events;
    private readonly IReadOnlyList<IRegistrationListener> _listeners;
    private readonly IReadOnlyList<ISessionListener> _sessionListeners;
    private readonly IReadOnlyList<ILeaveGuard> _leaveGuards;
    private readonly IReadOnlyList<IAdmissionPolicy> _admission;
    private readonly TimeProvider _time;

    public UserService(
        IUserStore store,
        IPasswordHasher hasher,
        ISessionStore sessions,
        UserOptions options,
        IEventPublisher events,
        IEnumerable<IRegistrationListener>? listeners = null,
        IEnumerable<ISessionListener>? sessionListeners = null,
        TimeProvider? time = null,
        IEnumerable<ILeaveGuard>? leaveGuards = null,
        IEnumerable<IAdmissionPolicy>? admission = null)
    {
        _store = store;
        _hasher = hasher;
        _sessions = sessions;
        _options = options;
        _events = events;
        _listeners = listeners?.ToList() ?? [];
        _sessionListeners = sessionListeners?.ToList() ?? [];
        _leaveGuards = leaveGuards?.ToList() ?? [];
        _admission = admission?.ToList() ?? [];
        _time = time ?? TimeProvider.System;
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    // ── Discovery: what should the client show for this UUID? ─────────────────

    /// <summary>
    /// Reports what a UUID means to this server so a freshly connected client knows whether to ask
    /// for a new username, a password, or an offer to rejoin.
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

    // ── First login ──────────────────────────────────────────────────────────

    /// <summary>
    /// First login: binds a username and password to a UUID and opens a session. A UUID whose account
    /// was erased may register again from scratch — the tombstone row is reused so its messages keep
    /// pointing at a real membership.
    /// </summary>
    public async Task<SessionResponse> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken)
    {
        RequireUserId(request.UserId);
        var username = UsernamePolicy.Validate(request.Username);
        ValidatePassword(request.Password);

        var existing = await _store.FindByIdAsync(request.UserId, cancellationToken);

        switch (existing?.Status)
        {
            case UserStatus.Active:
                throw ApiException.Conflict("already_registered",
                    "This UUID already has an account on this server. Log in instead.");

            case UserStatus.LeftDataPreserved:
                throw ApiException.Conflict("account_preserved",
                    "This UUID left the server with its data preserved. Rejoin with your old password instead.");

            case UserStatus.Removed:
                // Still out: say so. Out no longer: the account is there to rejoin.
                await AdmitAsync(request.UserId, AdmissionKind.Returning, null, cancellationToken);
                throw ApiException.Conflict("account_preserved",
                    "This UUID already has an account on this server. Rejoin with your old password instead.");
        }

        var normalized = UsernamePolicy.Normalize(username);
        await RequireUsernameFreeAsync(normalized, cancellationToken);
        await AdmitAsync(request.UserId, AdmissionKind.NewAccount, request.InviteCode, cancellationToken);

        var now = UtcNow;
        var user = new UserRecord
        {
            UserId = request.UserId,
            Username = username,
            UsernameNormalized = normalized,
            PasswordHash = _hasher.Hash(request.Password),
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

        return await OpenSessionAsync(user, cancellationToken);
    }

    // ── Returning ────────────────────────────────────────────────────────────

    /// <summary>Logs an existing member in by UUID (or by username, for a client that lost its UUID).</summary>
    public async Task<SessionResponse> LoginAsync(LoginRequest request, CancellationToken cancellationToken)
    {
        if (request.UserId is null && string.IsNullOrWhiteSpace(request.Username))
            throw ApiException.BadRequest("missing_identifier", "Provide either a userId or a username to log in.");

        var user = request.UserId is { } id
            ? await _store.FindByIdAsync(id, cancellationToken)
            : await _store.FindByUsernameAsync(UsernamePolicy.Normalize(request.Username!), cancellationToken);

        // A removed account whose removal is in force is told so; past it, it rejoins like a preserved one.
        if (user is { Status: UserStatus.Removed } removed)
            await AdmitAsync(removed.UserId, AdmissionKind.Returning, null, cancellationToken);

        // A preserved account is the one failure worth naming: the client has to be told to rejoin.
        if (user?.Status is UserStatus.LeftDataPreserved or UserStatus.Removed)
            throw ApiException.Forbidden("account_left",
                "This account left the server. Rejoin to restore it.");

        if (user is null || user.Status != UserStatus.Active || user.PasswordHash is null
            || !_hasher.Verify(request.Password ?? string.Empty, user.PasswordHash))
        {
            // Anything else is reported identically, so the API cannot be used to enumerate UUIDs.
            throw ApiException.Unauthorized("invalid_credentials", "The UUID, username or password is incorrect.");
        }

        var loggedIn = user with { LastLoginAtUtc = UtcNow };
        await _store.UpdateAsync(loggedIn, cancellationToken);

        return await OpenSessionAsync(loggedIn, cancellationToken);
    }

    /// <summary>
    /// Restores an account that left with its data preserved, provided the retention window has not
    /// closed. The username was held in reserve for exactly this, so it comes back with the account —
    /// and it can be used to find the account, for a client that no longer has the UUID.
    /// </summary>
    public async Task<SessionResponse> RejoinAsync(RejoinRequest request, CancellationToken cancellationToken)
    {
        if (request.UserId is null && string.IsNullOrWhiteSpace(request.Username))
            throw ApiException.BadRequest("missing_identifier", "Provide either a userId or a username to rejoin.");

        if (request.UserId is { } requestedId)
            RequireUserId(requestedId);

        var user = request.UserId is { } id
            ? await _store.FindByIdAsync(id, cancellationToken)
            : await _store.FindByUsernameAsync(UsernamePolicy.Normalize(request.Username!), cancellationToken);

        if (user is null || user.Status == UserStatus.Erased)
            throw ApiException.NotFound("no_preserved_account",
                "There is no preserved account for this UUID. Register a new one.");

        if (user.Status == UserStatus.Active)
            throw ApiException.Conflict("already_active", "This account is already a member. Log in instead.");

        if (user.PasswordHash is null || !_hasher.Verify(request.Password ?? string.Empty, user.PasswordHash))
            throw ApiException.Unauthorized("invalid_credentials", "The password is incorrect.");

        await AdmitAsync(user.UserId, AdmissionKind.Returning, null, cancellationToken);

        var now = UtcNow;
        var rejoined = user with
        {
            Status = UserStatus.Active,
            LastLoginAtUtc = now,
            LeftAtUtc = null,
            DataExpiresAtUtc = null
        };

        await _store.UpdateAsync(rejoined, cancellationToken);
        await _events.PublishAsync(ServerEventTypes.MemberJoined, new MemberEvent(rejoined.UserId, rejoined.Username));

        return await OpenSessionAsync(rejoined, cancellationToken);
    }

    // ── Signing in with a device key ─────────────────────────────────────────
    //
    // The three calls below are the account half of passwordless sign-in. They prove nothing
    // themselves: E2ee.DeviceAuthService has already verified a device's signature and certificate
    // before it calls any of them.

    /// <summary>
    /// Creates an account that has no password: whoever holds a device key the account's identity key
    /// certified is its owner. Same rules as <see cref="RegisterAsync"/> otherwise.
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
            PasswordHash = null,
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

        var rejoined = user with { Status = UserStatus.Active, LeftAtUtc = null, DataExpiresAtUtc = null };
        await _store.UpdateAsync(rejoined, cancellationToken);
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
        var loggedIn = user with { LastLoginAtUtc = UtcNow };
        await _store.UpdateAsync(loggedIn, cancellationToken);

        var session = _sessions.Create(loggedIn.UserId, loggedIn.Username!);
        if (!_sessions.BindDevice(session.Token, deviceId))
        {
            _sessions.Remove(session.Token);
            throw ApiException.Unauthorized("invalid_session", "The session could not be opened. Try again.");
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

    /// <summary>
    /// Replaces the password after confirming the current one, then re-issues the session: every
    /// session that was opened with the old password is dropped, including on other devices.
    /// </summary>
    public async Task<SessionResponse> ChangePasswordAsync(
        UserSession session, ChangePasswordRequest request, CancellationToken cancellationToken)
    {
        var user = await RequireActiveAsync(session, cancellationToken);

        if (user.PasswordHash is null || !_hasher.Verify(request.CurrentPassword ?? string.Empty, user.PasswordHash))
            throw ApiException.Unauthorized("invalid_credentials", "The current password is incorrect.");

        ValidatePassword(request.NewPassword);

        var updated = user with { PasswordHash = _hasher.Hash(request.NewPassword) };
        await _store.UpdateAsync(updated, cancellationToken);

        // One announcement for both halves: the old sessions going and the new one arriving are a
        // single change as far as anybody listening is concerned.
        _sessions.RemoveAllForUser(user.UserId);
        return await OpenSessionAsync(updated, cancellationToken);
    }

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
    /// Leaves the server for good. With <see cref="LeaveRequest.PreserveData"/> the username and
    /// password are held — and the username stays reserved — until the retention window closes, at
    /// which point <see cref="RetentionCleanupService"/> erases them. Without it, they are erased on
    /// the spot. Either way the UUID row survives, because messages are linked to the UUID.
    /// </summary>
    public async Task<LeaveResponse> LeaveAsync(
        UserSession session, LeaveRequest request, CancellationToken cancellationToken)
    {
        var user = await RequireActiveAsync(session, cancellationToken);

        // An account made by a device has no password to confirm with; what stands in for it is the
        // session being bound to one of the owner's devices, which a stolen token alone is not.
        if (user.PasswordHash is null)
        {
            if (session.DeviceId is null)
                throw ApiException.Forbidden("device_required",
                    "Leaving the server has to be confirmed from one of your devices.");
        }
        else if (!_hasher.Verify(request.Password ?? string.Empty, user.PasswordHash))
        {
            throw ApiException.Unauthorized("invalid_credentials",
                "The password is incorrect. Leaving the server has to be confirmed with your password.");
        }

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
                $"You have left the server. Your username and password are kept until {expiresAt:u} " +
                "so you can rejoin, and are deleted automatically after that.");
        }
        else
        {
            left = user.AsErased(now);

            response = new LeaveResponse(StateNames.Erased, null,
                "You have left the server and your username and password have been deleted. " +
                "Messages you sent remain, linked to your UUID.");
        }

        await _store.UpdateAsync(left, cancellationToken);
        _sessions.RemoveAllForUser(user.UserId);

        await AnnounceSessionsChangedAsync(user.UserId, cancellationToken);
        await _events.PublishAsync(ServerEventTypes.MemberLeft, new MemberEvent(left.UserId, left.Username, MemberLeftReasons.Left));

        return response;
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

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

    private void ValidatePassword(string? password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < _options.MinimumPasswordLength)
            throw ApiException.BadRequest("weak_password",
                $"A password must be at least {_options.MinimumPasswordLength} characters long.");

        if (password.Length > _options.MaximumPasswordLength)
            throw ApiException.BadRequest("weak_password",
                $"A password may be at most {_options.MaximumPasswordLength} characters long.");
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
