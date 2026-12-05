using RaindropServer.Members;
using RaindropServer.Users;

namespace RaindropServer.Dashboard;

/// <summary>A kick or ban as the dashboard lists it.</summary>
public sealed record DashboardBan(
    Guid UserId, string? Username, string Kind, DateTime? UntilUtc, string? Reason, DateTime RemovedAtUtc);

/// <param name="Kind">"kick" or "ban".</param>
/// <param name="Hours">How long a kick lasts; left out for a ban.</param>
/// <param name="Reason">Why, for whoever reads the list later.</param>
public sealed record DashboardRemoval(string? Kind, double? Hours, string? Reason);

/// <summary>An invite as the dashboard lists it — never with its code, which only its maker saw.</summary>
public sealed record DashboardInvite(Guid InviteId, DateTime CreatedAtUtc, DateTime? ExpiresAtUtc, int? MaxUses, int Uses);

/// <summary>A new invite: its code, shown this once, and the invite.</summary>
public sealed record DashboardCreatedInvite(string Code, DashboardInvite Invite);

/// <param name="MaxUses">How many may join with it; left out, any number.</param>
/// <param name="Days">How long it works; left out, until it is withdrawn.</param>
public sealed record DashboardCreateInvite(int? MaxUses, double? Days);

/// <summary>
/// Removing members and inviting new ones from the dashboard: the page's face of
/// <see cref="ModerationService"/>'s console methods. Whoever is signed in owns the server, so nothing
/// here checks a permission, but every other rule holds (an owner cannot be removed, a kick has an end
/// within the server's limit). Each change is written to the dashboard's audit log.
/// </summary>
public sealed class DashboardModeration
{
    private readonly ModerationService _moderation;
    private readonly IUserStore _users;
    private readonly DashboardOptions _options;
    private readonly TimeProvider _time;

    public DashboardModeration(ModerationService moderation, IUserStore users, DashboardOptions options, TimeProvider time)
    {
        _moderation = moderation;
        _users = users;
        _options = options;
        _time = time;
    }

    public async Task<IReadOnlyList<DashboardBan>> ListBansAsync(CancellationToken cancellationToken) =>
        (await _moderation.ListBansFromConsoleAsync(cancellationToken)).Select(View).ToList();

    public async Task<DashboardBan> RemoveAsync(
        Guid userId, DashboardRemoval request, string owner, CancellationToken cancellationToken)
    {
        var kind = request.Kind?.Trim().ToLowerInvariant() switch
        {
            "kick" => RemovalKind.Kick,
            "ban" => RemovalKind.Ban,
            _ => throw ApiException.BadRequest("invalid_removal", "Say whether this is a kick or a ban.")
        };

        DateTime? until = kind == RemovalKind.Kick && request.Hours is { } hours and > 0
            ? _time.GetUtcNow().UtcDateTime.AddHours(hours)
            : null;

        var removed = await _moderation.RemoveFromConsoleAsync(userId, kind, until, request.Reason, cancellationToken);
        var name = removed.Username ?? userId.ToString();
        _options.Audit(kind == RemovalKind.Kick
            ? $"'{owner}' removed '{name}' until {until:u}"
            : $"'{owner}' banned '{name}'");

        return View(removed);
    }

    public async Task<bool> UnbanAsync(Guid userId, string owner, CancellationToken cancellationToken)
    {
        var lifted = await _moderation.UnbanFromConsoleAsync(userId, cancellationToken);
        if (lifted)
        {
            var name = (await _users.FindByIdAsync(userId, cancellationToken))?.Username ?? userId.ToString();
            _options.Audit($"'{owner}' let '{name}' back in");
        }

        return lifted;
    }

    public async Task<IReadOnlyList<DashboardInvite>> ListInvitesAsync(CancellationToken cancellationToken) =>
        (await _moderation.ListInvitesFromConsoleAsync(cancellationToken)).Select(View).ToList();

    public async Task<DashboardCreatedInvite> CreateInviteAsync(
        DashboardCreateInvite request, string owner, CancellationToken cancellationToken)
    {
        DateTime? expires = request.Days is { } days ? _time.GetUtcNow().UtcDateTime.AddDays(days) : null;
        var created = await _moderation.CreateInviteFromConsoleAsync(request.MaxUses, expires, cancellationToken);
        _options.Audit($"'{owner}' made an invite ({created.Invite.InviteId})");
        return new DashboardCreatedInvite(created.Code, View(created.Invite));
    }

    public async Task<bool> RevokeInviteAsync(Guid inviteId, string owner, CancellationToken cancellationToken)
    {
        var revoked = await _moderation.RevokeInviteFromConsoleAsync(inviteId, cancellationToken);
        if (revoked)
            _options.Audit($"'{owner}' withdrew the invite {inviteId}");
        return revoked;
    }

    private static DashboardBan View(BanView view) => new(
        view.Ban.UserId, view.Username, view.Ban.Kind == RemovalKind.Kick ? "kick" : "ban",
        view.Ban.UntilUtc, view.Ban.Reason, view.Ban.RemovedAtUtc);

    private static DashboardInvite View(InviteRecord invite) => new(
        invite.InviteId, invite.CreatedAtUtc, invite.ExpiresAtUtc, invite.MaxUses, invite.Uses);
}
