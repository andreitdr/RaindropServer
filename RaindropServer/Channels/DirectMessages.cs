using System.Security.Cryptography;
using System.Text;
using RaindropServer.Events;
using RaindropServer.Roles;
using RaindropServer.Users;

namespace RaindropServer.Channels;

/// <summary>Who has blocked whom in direct messages (schema migration 7).</summary>
public interface IMemberBlockStore
{
    /// <summary>Blocks; returns whether it was not blocked already.</summary>
    Task<bool> BlockAsync(Guid blockerId, Guid blockedId, DateTime atUtc, CancellationToken cancellationToken);

    /// <summary>Lifts a block; returns whether there was one.</summary>
    Task<bool> UnblockAsync(Guid blockerId, Guid blockedId, CancellationToken cancellationToken);

    /// <summary>Whom <paramref name="blockerId"/> has blocked, oldest first.</summary>
    Task<IReadOnlyList<Guid>> ListBlockedAsync(Guid blockerId, CancellationToken cancellationToken);

    /// <summary>Whether either of the two has blocked the other.</summary>
    Task<bool> EitherBlockedAsync(Guid a, Guid b, CancellationToken cancellationToken);
}

/// <summary>
/// Direct messages: a text channel between two members that nobody else can see, read or join the
/// encryption of — not the server's owner, not an administrator. What keeps them out is
/// <see cref="RolePermissionResolver"/>, which answers for a direct channel before any role is consulted;
/// everything that decides who hears about or takes part in a channel asks it.
/// </summary>
/// <remarks>
/// One channel per pair: its name is reserved, made from the two ids, and channel names are unique. A name
/// a member could never type (it starts with <c>@</c>, which <see cref="ChannelNamePolicy"/> refuses), so
/// no channel can take it first.
/// </remarks>
public sealed class DirectMessageService
{
    private readonly ChannelService _channels;
    private readonly IChannelStore _store;
    private readonly IUserStore _users;
    private readonly IMemberBlockStore _blocks;
    private readonly IPermissionResolver _permissions;
    private readonly ChannelOptions _options;
    private readonly TimeProvider _time;

    public DirectMessageService(
        ChannelService channels,
        IChannelStore store,
        IUserStore users,
        IMemberBlockStore blocks,
        IPermissionResolver permissions,
        ChannelOptions options,
        TimeProvider? time = null)
    {
        _channels = channels;
        _store = store;
        _users = users;
        _blocks = blocks;
        _permissions = permissions;
        _options = options;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The reserved name of the direct channel between two members, whichever way round.</summary>
    public static string NameFor(Guid a, Guid b)
    {
        var (low, high) = Order(a, b);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"raindrop/direct/v1\n{low:D}\n{high:D}"));
        return "@dm:" + Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }

    /// <summary>The direct channel with <paramref name="userId"/>, made if there is none yet.</summary>
    public async Task<ChannelSummary> OpenAsync(UserSession session, Guid userId, CancellationToken cancellationToken)
    {
        if (!_options.AllowDirectMessages)
            throw ApiException.Conflict("direct_messages_disabled", "Direct messages are turned off on this server.");
        if (userId == session.UserId)
            throw ApiException.BadRequest("invalid_direct", "A direct channel is with somebody else.");

        (await _permissions.GetAsync(session.UserId, null, cancellationToken))
            .Require(Permission.SendMessages, "send direct messages on this server");

        var other = userId == Guid.Empty ? null : await _users.FindByIdAsync(userId, cancellationToken);
        if (other is null || other.Status != UserStatus.Active)
            throw ApiException.NotFound("member_not_found", "There is no such member on this server.");

        var name = NameFor(session.UserId, userId);
        var channel = await _store.FindByNameAsync(name, cancellationToken);
        if (channel is null)
        {
            var (low, high) = Order(session.UserId, userId);
            var made = new ChannelRecord
            {
                ChannelId = Guid.NewGuid(),
                Type = ChannelType.Text,
                Name = name,
                NameNormalized = name,
                CreatedBy = session.UserId,
                CreatedAtUtc = _time.GetUtcNow().UtcDateTime,
                DirectA = low,
                DirectB = high
            };

            try
            {
                await _store.InsertAsync(made, cancellationToken);
                channel = made;
                await _channels.PublishChannelAsync(ServerEventTypes.ChannelCreated, made);
            }
            catch (ApiException e) when (e.Code == "channel_name_taken")
            {
                // The other one opened it at the same moment.
                channel = await _store.FindByNameAsync(name, cancellationToken);
                if (channel is null)
                    throw;
            }
        }

        return ChannelService.ToSummary(channel, await _permissions.GetAsync(session.UserId, channel, cancellationToken));
    }

    /// <summary>Blocks a member; returns whether they were not blocked already.</summary>
    public async Task<bool> BlockAsync(UserSession session, Guid userId, CancellationToken cancellationToken)
    {
        if (userId == session.UserId || userId == Guid.Empty)
            throw ApiException.BadRequest("invalid_direct", "Nobody can block themselves.");
        if (await _users.FindByIdAsync(userId, cancellationToken) is null)
            throw ApiException.NotFound("member_not_found", "There is no such member on this server.");

        var changed = await _blocks.BlockAsync(session.UserId, userId, _time.GetUtcNow().UtcDateTime, cancellationToken);
        if (changed)
            await AnnounceAsync(session.UserId, userId, cancellationToken);
        return changed;
    }

    /// <summary>Lifts a block; returns whether there was one.</summary>
    public async Task<bool> UnblockAsync(UserSession session, Guid userId, CancellationToken cancellationToken)
    {
        var changed = await _blocks.UnblockAsync(session.UserId, userId, cancellationToken);
        if (changed)
            await AnnounceAsync(session.UserId, userId, cancellationToken);
        return changed;
    }

    public Task<IReadOnlyList<Guid>> ListBlockedAsync(UserSession session, CancellationToken cancellationToken) =>
        _blocks.ListBlockedAsync(session.UserId, cancellationToken);

    /// <summary>
    /// What the two may do in their direct channel changed: each hears it with their own permissions, so the
    /// composer closes or opens. Not why: the one blocked sees only that they cannot post.
    /// </summary>
    private async Task AnnounceAsync(Guid a, Guid b, CancellationToken cancellationToken)
    {
        if (await _store.FindByNameAsync(NameFor(a, b), cancellationToken) is { IsDirect: true } channel)
            await _channels.PublishChannelAsync(ChannelLayoutService.ChannelUpdated, channel);
    }

    private static (Guid Low, Guid High) Order(Guid a, Guid b) =>
        string.CompareOrdinal(a.ToString("D"), b.ToString("D")) <= 0 ? (a, b) : (b, a);
}
