using RaindropServer.Channels;
using RaindropServer.Users;

namespace RaindropServer.Roles;

/// <summary>
/// Turns the roles a member holds into what they may do. The union of every role's permissions, plus
/// the <see cref="RoleKind.Everyone"/> role that every member holds without being given it.
/// </summary>
/// <remarks>
/// Roles are the only source of permissions: nothing is granted to a person directly, and creating a
/// channel gives its creator nothing a role does not. Roles are server-wide, so the channel passed in
/// does not change the answer today; it is the seam per-channel role overrides would use, and nothing
/// outside this class would change.
/// </remarks>
public sealed class RolePermissionResolver : IPermissionResolver
{
    private readonly IRoleStore _roles;
    private readonly IUserStore _users;
    private readonly RolePermissionCache _cache;
    private readonly IMemberBlockStore? _blocks;
    private readonly ChannelOptions? _options;

    public RolePermissionResolver(
        IRoleStore roles,
        IUserStore users,
        RolePermissionCache cache,
        IMemberBlockStore? blocks = null,
        ChannelOptions? options = null)
    {
        _roles = roles;
        _users = users;
        _cache = cache;
        _blocks = blocks;
        _options = options;
    }

    /// <inheritdoc />
    public async Task<Permission> GetAsync(
        Guid userId, ChannelRecord? channel, CancellationToken cancellationToken)
    {
        // Sessions outlive the account behind them — a member can leave in one session while another
        // still holds a token — so membership is re-checked here rather than trusted from the token.
        // It is also what makes role assignments safe to keep after somebody leaves: they grant
        // nothing until the account is active again.
        var user = await _users.FindByIdAsync(userId, cancellationToken);

        if (user is null || user.Status != UserStatus.Active)
            return Permission.None;

        var serverWide = (await GetServerWideAsync(userId, cancellationToken)).Expand();
        return channel is { IsDirect: true }
            ? await DirectAsync(userId, channel, serverWide, cancellationToken)
            : serverWide;
    }

    /// <summary>
    /// A direct channel answers before any role, administrator included: anybody but its two members gets
    /// nothing, so they cannot see it, read it, hear of it or join its encryption group. Its members may see
    /// it always, and post (with files, if their roles allow them files) while the server allows direct
    /// messages, their roles let them post, and neither has blocked the other. Nobody manages it.
    /// </summary>
    private async Task<Permission> DirectAsync(
        Guid userId, ChannelRecord channel, Permission serverWide, CancellationToken cancellationToken)
    {
        if (!channel.Participants.Contains(userId))
            return Permission.None;

        var granted = Permission.ViewChannel;
        if ((_options?.AllowDirectMessages ?? true)
            && serverWide.Allows(Permission.SendMessages)
            && !(_blocks is not null
                 && await _blocks.EitherBlockedAsync(channel.DirectA!.Value, channel.DirectB!.Value, cancellationToken)))
            granted |= Permission.SendMessages | (serverWide & Permission.AttachFiles);

        return granted;
    }

    /// <summary>
    /// The union of every role a member holds, before <see cref="Permission.Administrator"/> is
    /// expanded. Cached, because a channel list asks for it
    /// once per channel.
    /// </summary>
    internal async Task<Permission> GetServerWideAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (_cache.TryGet(userId, out var cached))
            return cached;

        // Everyone is not an assignment, so it is read separately and folded in for every member.
        var everyone = await _roles.FindByKindAsync(RoleKind.Everyone, cancellationToken);
        var permissions = everyone?.Permissions ?? Permission.None;

        foreach (var role in await _roles.ListForUserAsync(userId, cancellationToken))
            permissions |= role.Permissions;

        _cache.Set(userId, permissions);
        return permissions;
    }
}
