using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using RaindropServer.Events;
using RaindropServer.Roles;
using RaindropServer.Users;

namespace RaindropServer.Members;

/// <summary>A removal, with the name of the member it is about.</summary>
/// <param name="Ban">The removal.</param>
/// <param name="Username">Their username, when the account still has one.</param>
public sealed record BanView(ServerBanRecord Ban, string? Username);

/// <summary>A new invite and its code — the one time the code is known to anybody but its holder.</summary>
public sealed record CreatedInvite(string Code, InviteRecord Invite);

/// <summary>
/// Removing members from the server — a kick for a while, a ban until lifted — and the invites that let
/// new ones in when registration is invite-only. Every rule lives here; the gRPC service, the console and
/// the dashboard only call it. The console and the dashboard are the owner's, so their twins
/// (<c>*FromConsoleAsync</c>) skip the permission check but keep every other rule.
/// </summary>
/// <remarks>
/// Removing a member changes their account to <see cref="UserStatus.Removed"/>, which is all the rest of
/// the server needs: <see cref="IPermissionResolver"/> grants a non-member nothing, the roster leaves
/// them out, and <c>member.left</c> has every channel's encrypted group commit them out. Whether they may
/// come back is decided at the door, by <see cref="ModerationAdmission"/>.
/// </remarks>
public sealed class ModerationService
{
    private const int MaximumReasonLength = 500;

    private readonly IUserStore _users;
    private readonly IServerBanStore _bans;
    private readonly IInviteStore _invites;
    private readonly IRoleStore _roles;
    private readonly IPermissionResolver _permissions;
    private readonly ISessionStore _sessions;
    private readonly IReadOnlyList<ISessionListener> _sessionListeners;
    private readonly IEventConnectionRegistry _connections;
    private readonly IEventPublisher _events;
    private readonly UserOptions _options;
    private readonly TimeProvider _time;

    public ModerationService(
        IUserStore users,
        IServerBanStore bans,
        IInviteStore invites,
        IRoleStore roles,
        IPermissionResolver permissions,
        ISessionStore sessions,
        IEnumerable<ISessionListener> sessionListeners,
        IEventConnectionRegistry connections,
        IEventPublisher events,
        UserOptions options,
        TimeProvider? time = null)
    {
        _users = users;
        _bans = bans;
        _invites = invites;
        _roles = roles;
        _permissions = permissions;
        _sessions = sessions;
        _sessionListeners = sessionListeners.ToList();
        _connections = connections;
        _events = events;
        _options = options;
        _time = time ?? TimeProvider.System;
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    // ── Removing ─────────────────────────────────────────────────────────────

    /// <summary>
    /// Removes <paramref name="userId"/>: a kick until <paramref name="until"/> (needs <c>kick_members</c>)
    /// or a ban (needs <c>ban_members</c>, and no <paramref name="until"/>).
    /// </summary>
    public async Task<BanView> RemoveAsync(
        UserSession caller, Guid userId, RemovalKind kind, DateTime? until, string? reason,
        CancellationToken cancellationToken)
    {
        var granted = await _permissions.GetAsync(caller.UserId, null, cancellationToken);
        granted.Require(PermissionFor(kind), kind == RemovalKind.Kick ? "kick members" : "ban members");

        if (userId == caller.UserId)
            throw ApiException.Forbidden("cannot_remove_member", "You cannot remove yourself; leave the server instead.");

        return await RemoveCoreAsync(caller.UserId, granted, userId, kind, until, reason, cancellationToken);
    }

    /// <summary><see cref="RemoveAsync"/> for the server's owner, at the console or the dashboard.</summary>
    public Task<BanView> RemoveFromConsoleAsync(
        Guid userId, RemovalKind kind, DateTime? until, string? reason, CancellationToken cancellationToken) =>
        RemoveCoreAsync(null, PermissionNames.All, userId, kind, until, reason, cancellationToken);

    private async Task<BanView> RemoveCoreAsync(
        Guid? removedBy, Permission granted, Guid userId, RemovalKind kind, DateTime? until, string? reason,
        CancellationToken cancellationToken)
    {
        var now = UtcNow;
        var untilUtc = CheckUntil(kind, until, now);
        reason = CheckReason(reason);

        var target = await _users.FindByIdAsync(userId, cancellationToken)
                     ?? throw ApiException.NotFound("member_not_found", "There is no such member on this server.");

        // An owner is never removed: there is no account above them to put that right. Ownership is
        // handed on first, then they can be removed like anybody else.
        var theirRoles = await _roles.ListForUserAsync(userId, cancellationToken);
        if (theirRoles.Any(role => role.Kind == RoleKind.Owner))
            throw ApiException.Forbidden("cannot_remove_member", "An owner of the server cannot be removed.");

        // Nobody removes somebody who can do something they cannot — the same rule that keeps a role
        // from being handed out by somebody who does not hold it. Read from their roles rather than the
        // resolver, which grants a member who has left nothing at all.
        var theirs = theirRoles.Aggregate(Permission.None, (all, role) => all | role.Permissions).Expand();
        if ((theirs & ~granted.Expand()) != Permission.None)
            throw ApiException.Forbidden("cannot_remove_member",
                "That member holds permissions you do not, so you cannot remove them.");

        var ban = new ServerBanRecord(userId, kind, untilUtc, reason, removedBy, now);
        await _bans.PutAsync(ban, cancellationToken);

        // Only somebody still here leaves. Somebody who had left, or was already removed, keeps their
        // state; the ban list alone keeps them out — and a departed member's data still expires on time.
        if (target.Status == UserStatus.Active)
        {
            await _users.UpdateAsync(target with { Status = UserStatus.Removed, LeftAtUtc = now }, cancellationToken);
            await EndSessionsAsync(userId, cancellationToken);
            await _events.PublishAsync(ServerEventTypes.MemberLeft, new MemberEvent(
                userId, target.Username, kind == RemovalKind.Kick ? MemberLeftReasons.Kicked : MemberLeftReasons.Banned));
        }

        return new BanView(ban, target.Username);
    }

    /// <summary>
    /// Lifts a member's kick or ban early. Needs the permission removing them that way needs. They come
    /// back by signing in, as anybody who left does; nothing is changed for them until then.
    /// </summary>
    public async Task<bool> UnbanAsync(UserSession caller, Guid userId, CancellationToken cancellationToken)
    {
        var ban = await _bans.FindAsync(userId, cancellationToken);
        if (ban is null)
            return false;

        var granted = await _permissions.GetAsync(caller.UserId, null, cancellationToken);
        granted.Require(PermissionFor(ban.Kind), ban.Kind == RemovalKind.Kick ? "lift kicks" : "lift bans");

        return await _bans.DeleteAsync(userId, cancellationToken);
    }

    /// <summary><see cref="UnbanAsync"/> for the server's owner.</summary>
    public Task<bool> UnbanFromConsoleAsync(Guid userId, CancellationToken cancellationToken) =>
        _bans.DeleteAsync(userId, cancellationToken);

    /// <summary>Every kick and ban still in force, newest first. Needs <c>kick_members</c> or <c>ban_members</c>.</summary>
    public async Task<IReadOnlyList<BanView>> ListBansAsync(UserSession caller, CancellationToken cancellationToken)
    {
        var granted = await _permissions.GetAsync(caller.UserId, null, cancellationToken);
        if (!granted.Allows(Permission.KickMembers) && !granted.Allows(Permission.BanMembers))
            throw ApiException.Forbidden("missing_permission", "You do not have permission to see who was removed.");

        return await ListBansFromConsoleAsync(cancellationToken);
    }

    /// <summary><see cref="ListBansAsync"/> for the server's owner.</summary>
    public async Task<IReadOnlyList<BanView>> ListBansFromConsoleAsync(CancellationToken cancellationToken)
    {
        var now = UtcNow;
        var views = new List<BanView>();

        foreach (var ban in await _bans.ListAsync(cancellationToken))
        {
            if (!ban.InForceAt(now))
                continue;

            var user = await _users.FindByIdAsync(ban.UserId, cancellationToken);
            views.Add(new BanView(ban, user?.Username));
        }

        return views;
    }

    // ── Invites ──────────────────────────────────────────────────────────────

    /// <summary>Makes an invite. Needs <c>create_invites</c>.</summary>
    public async Task<CreatedInvite> CreateInviteAsync(
        UserSession caller, int? maxUses, DateTime? expiresAt, CancellationToken cancellationToken)
    {
        await RequireInvitesAsync(caller, cancellationToken);
        return await CreateInviteCoreAsync(caller.UserId, maxUses, expiresAt, cancellationToken);
    }

    /// <summary><see cref="CreateInviteAsync"/> for the server's owner.</summary>
    public Task<CreatedInvite> CreateInviteFromConsoleAsync(int? maxUses, DateTime? expiresAt, CancellationToken cancellationToken) =>
        CreateInviteCoreAsync(null, maxUses, expiresAt, cancellationToken);

    private async Task<CreatedInvite> CreateInviteCoreAsync(
        Guid? createdBy, int? maxUses, DateTime? expiresAt, CancellationToken cancellationToken)
    {
        var now = UtcNow;

        if (maxUses is < 1)
            throw ApiException.BadRequest("invalid_invite", "An invite has to let at least one person in.");
        if (expiresAt is { } expires && expires.ToUniversalTime() <= now)
            throw ApiException.BadRequest("invalid_invite", "An invite has to expire in the future.");

        var code = InviteCodes.Generate();
        var invite = new InviteRecord(
            Guid.NewGuid(), InviteCodes.Hash(code), createdBy, now, expiresAt?.ToUniversalTime(), maxUses, 0, null);

        await _invites.InsertAsync(invite, cancellationToken);
        return new CreatedInvite(code, invite);
    }

    /// <summary>Every invite that can still be used, newest first. Needs <c>create_invites</c>.</summary>
    public async Task<IReadOnlyList<InviteRecord>> ListInvitesAsync(UserSession caller, CancellationToken cancellationToken)
    {
        await RequireInvitesAsync(caller, cancellationToken);
        return await ListInvitesFromConsoleAsync(cancellationToken);
    }

    /// <summary><see cref="ListInvitesAsync"/> for the server's owner.</summary>
    public async Task<IReadOnlyList<InviteRecord>> ListInvitesFromConsoleAsync(CancellationToken cancellationToken)
    {
        var now = UtcNow;
        return (await _invites.ListAsync(cancellationToken)).Where(invite => invite.UsableAt(now)).ToList();
    }

    /// <summary>Withdraws an invite. Needs <c>create_invites</c>.</summary>
    public async Task<bool> RevokeInviteAsync(UserSession caller, Guid inviteId, CancellationToken cancellationToken)
    {
        await RequireInvitesAsync(caller, cancellationToken);
        return await RevokeInviteFromConsoleAsync(inviteId, cancellationToken);
    }

    /// <summary><see cref="RevokeInviteAsync"/> for the server's owner.</summary>
    public async Task<bool> RevokeInviteFromConsoleAsync(Guid inviteId, CancellationToken cancellationToken)
    {
        var invite = await _invites.FindAsync(inviteId, cancellationToken);
        if (invite is null || !invite.UsableAt(UtcNow))
            return false;

        return await _invites.RevokeAsync(inviteId, UtcNow, cancellationToken);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static Permission PermissionFor(RemovalKind kind) =>
        kind == RemovalKind.Kick ? Permission.KickMembers : Permission.BanMembers;

    private DateTime? CheckUntil(RemovalKind kind, DateTime? until, DateTime now)
    {
        switch (kind)
        {
            case RemovalKind.Ban when until is not null:
                throw ApiException.BadRequest("invalid_removal", "A ban lasts until it is lifted; it takes no end time.");

            case RemovalKind.Ban:
                return null;

            case RemovalKind.Kick when until is not { } end:
                throw ApiException.BadRequest("invalid_removal", "A kick needs a time to end.");

            case RemovalKind.Kick:
            {
                var endUtc = until.Value.ToUniversalTime();
                if (endUtc <= now)
                    throw ApiException.BadRequest("invalid_removal", "A kick has to end in the future.");
                if (endUtc - now > _options.MaximumKickDuration)
                    throw ApiException.BadRequest("invalid_removal",
                        $"A kick may last at most {_options.MaximumKickDuration.TotalDays:0.##} days; ban them instead.");
                return endUtc;
            }

            default:
                throw ApiException.BadRequest("invalid_removal", "Say whether this is a kick or a ban.");
        }
    }

    private static string? CheckReason(string? reason)
    {
        var trimmed = reason?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return null;

        return trimmed.Length > MaximumReasonLength
            ? throw ApiException.BadRequest("invalid_removal", $"A reason may be at most {MaximumReasonLength} characters.")
            : trimmed;
    }

    private async Task RequireInvitesAsync(UserSession caller, CancellationToken cancellationToken) =>
        (await _permissions.GetAsync(caller.UserId, null, cancellationToken))
            .Require(Permission.CreateInvites, "manage invites");

    /// <summary>
    /// Ends every session the member has and tells their open streams why, so the client says "removed"
    /// instead of quietly signing in again.
    /// </summary>
    private async Task EndSessionsAsync(Guid userId, CancellationToken cancellationToken)
    {
        _connections.CloseUser(userId, EventCloseReason.Removed);
        _sessions.RemoveAllForUser(userId);

        foreach (var listener in _sessionListeners)
        {
            try
            {
                await listener.OnSessionsChangedAsync(userId, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine($"[raindrop] {listener.GetType().Name} failed for removed member {userId}: {ex.Message}");
            }
        }
    }
}

/// <summary>
/// The door: refuses a member whose kick or ban is in force, and a new account without a valid invite
/// on a server whose registration is invite-only. An invite presented on an open server is still spent,
/// so the list of who joined with which stays whole.
/// </summary>
public sealed class ModerationAdmission : IAdmissionPolicy
{
    private readonly IServerBanStore _bans;
    private readonly IInviteStore _invites;
    private readonly UserOptions _options;
    private readonly TimeProvider _time;

    public ModerationAdmission(IServerBanStore bans, IInviteStore invites, UserOptions options, TimeProvider? time = null)
    {
        _bans = bans;
        _invites = invites;
        _options = options;
        _time = time ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task AdmitAsync(AdmissionRequest request, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;

        // Checked by UUID whatever the account's state, so an erased account cannot register its way
        // round a ban.
        if (await _bans.FindAsync(request.UserId, cancellationToken) is { } ban)
        {
            if (ban.InForceAt(now))
                throw Banned(ban);

            // Over: forgotten as it is noticed.
            await _bans.DeleteAsync(request.UserId, cancellationToken);
        }

        if (request.Kind != AdmissionKind.NewAccount)
            return;

        var used = request.InviteCode is { } code
            ? await _invites.TryUseAsync(InviteCodes.Hash(code), request.UserId, now, cancellationToken)
            : null;

        if (_options.Registration != RegistrationMode.Invite || used is not null)
            return;

        throw request.InviteCode is null
            ? ApiException.Forbidden("invite_required", "Joining this server needs an invite code from one of its members.")
            : ApiException.Forbidden("invite_invalid",
                "That invite code does not work: it may be mistyped, used up, expired or withdrawn.");
    }

    private static ApiException Banned(ServerBanRecord ban) => ban.UntilUtc is { } until
        ? new ApiException(ApiErrorKind.Forbidden, "banned",
            $"You were removed from this server until {until:u}.")
        {
            Metadata = new Dictionary<string, string>
            {
                ["until"] = until.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
            }
        }
        : ApiException.Forbidden("banned", "You are banned from this server.");
}

/// <summary>
/// Invite codes: sixteen characters of Crockford's base32 (80 bits, no I, L, O or U), shown in groups of
/// four. Only the hash of a code is ever stored.
/// </summary>
public static class InviteCodes
{
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private const int Length = 16;

    /// <summary>A fresh code, e.g. <c>7K3M-QX2R-9TBD-W4HN</c>.</summary>
    public static string Generate()
    {
        var characters = new char[Length];
        for (var i = 0; i < Length; i++)
            characters[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];

        return string.Join('-', Enumerable.Range(0, Length / 4).Select(group => new string(characters, group * 4, 4)));
    }

    /// <summary>
    /// SHA-256 of the code as typed, normalised: case, spaces and dashes ignored, and the letters people
    /// confuse with digits read as those digits — so a code read aloud or retyped still works.
    /// </summary>
    public static string Hash(string code)
    {
        var normalized = new StringBuilder(code.Length);
        foreach (var character in code.ToUpperInvariant())
        {
            switch (character)
            {
                case '-' or ' ' or '\t':
                    continue;
                case 'O':
                    normalized.Append('0');
                    break;
                case 'I' or 'L':
                    normalized.Append('1');
                    break;
                default:
                    normalized.Append(character);
                    break;
            }
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized.ToString())));
    }
}
