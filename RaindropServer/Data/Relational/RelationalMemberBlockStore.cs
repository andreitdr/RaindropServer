using System.Data.Common;
using RaindropServer.Channels;

namespace RaindropServer.Data.Relational;

/// <summary>The <see cref="IMemberBlockStore"/> every SQL driver shares (schema migration 7).</summary>
internal sealed class RelationalMemberBlockStore : RelationalStore, IMemberBlockStore
{
    public const string Table = "raindrop_member_blocks";

    public RelationalMemberBlockStore(RelationalDatabaseDriver driver, string connectionString)
        : base(driver, connectionString)
    {
    }

    public async Task<bool> BlockAsync(Guid blockerId, Guid blockedId, DateTime atUtc, CancellationToken cancellationToken)
    {
        if (await IsBlockedAsync(blockerId, blockedId, cancellationToken))
            return false;

        try
        {
            await ExecuteAsync($"INSERT INTO {Table} (blocker_id, blocked_id, created_at) VALUES (@blocker, @blocked, @at)",
                command =>
                {
                    AddValue(command, "@blocker", blockerId.ToString());
                    AddValue(command, "@blocked", blockedId.ToString());
                    AddTimestamp(command, "@at", atUtc);
                },
                cancellationToken);
            return true;
        }
        catch (DbException)
        {
            // The same block made at the same moment from another device.
            if (await IsBlockedAsync(blockerId, blockedId, cancellationToken))
                return false;
            throw;
        }
    }

    public async Task<bool> UnblockAsync(Guid blockerId, Guid blockedId, CancellationToken cancellationToken) =>
        await ExecuteAsync($"DELETE FROM {Table} WHERE blocker_id = @blocker AND blocked_id = @blocked",
            command =>
            {
                AddValue(command, "@blocker", blockerId.ToString());
                AddValue(command, "@blocked", blockedId.ToString());
            },
            cancellationToken) > 0;

    public Task<IReadOnlyList<Guid>> ListBlockedAsync(Guid blockerId, CancellationToken cancellationToken) =>
        ReadManyAsync($"SELECT blocked_id FROM {Table} WHERE blocker_id = @blocker ORDER BY created_at, blocked_id",
            command => AddValue(command, "@blocker", blockerId.ToString()),
            reader => Guid.Parse(reader.GetString(0)),
            cancellationToken);

    public async Task<bool> EitherBlockedAsync(Guid a, Guid b, CancellationToken cancellationToken) =>
        await FindOneAsync(
            $"""
             SELECT blocker_id FROM {Table}
             WHERE (blocker_id = @a AND blocked_id = @b) OR (blocker_id = @b AND blocked_id = @a)
             """,
            command =>
            {
                AddValue(command, "@a", a.ToString());
                AddValue(command, "@b", b.ToString());
            },
            reader => reader.GetString(0),
            cancellationToken) is not null;

    private async Task<bool> IsBlockedAsync(Guid blockerId, Guid blockedId, CancellationToken cancellationToken) =>
        await FindOneAsync($"SELECT blocker_id FROM {Table} WHERE blocker_id = @blocker AND blocked_id = @blocked",
            command =>
            {
                AddValue(command, "@blocker", blockerId.ToString());
                AddValue(command, "@blocked", blockedId.ToString());
            },
            reader => reader.GetString(0),
            cancellationToken) is not null;
}
