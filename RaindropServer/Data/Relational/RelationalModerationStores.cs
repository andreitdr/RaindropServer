using System.Data.Common;
using System.Globalization;
using RaindropServer.Members;

namespace RaindropServer.Data.Relational;

/// <summary>The ban list, in <c>raindrop_server_bans</c> (schema migration 1).</summary>
internal sealed class RelationalServerBanStore : RelationalStore, IServerBanStore
{
    public const string Table = "raindrop_server_bans";

    private const string Columns = "user_id, kind, until_at, reason, removed_by, removed_at";

    public RelationalServerBanStore(RelationalDatabaseDriver driver, string connectionString)
        : base(driver, connectionString)
    {
    }

    public Task<ServerBanRecord?> FindAsync(Guid userId, CancellationToken cancellationToken) =>
        FindOneAsync($"SELECT {Columns} FROM {Table} WHERE user_id = @user_id",
            command => AddValue(command, "@user_id", userId.ToString()),
            Read,
            cancellationToken);

    public Task PutAsync(ServerBanRecord ban, CancellationToken cancellationToken) =>
        // Delete then insert: the three dialects spell an upsert three ways.
        InTransactionAsync(async (connection, transaction) =>
        {
            await using (var delete = connection.CreateCommand())
            {
                delete.Transaction = transaction;
                delete.CommandText = $"DELETE FROM {Table} WHERE user_id = @user_id";
                AddValue(delete, "@user_id", ban.UserId.ToString());
                await delete.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText =
                $"INSERT INTO {Table} ({Columns}) VALUES (@user_id, @kind, @until_at, @reason, @removed_by, @removed_at)";
            AddValue(insert, "@user_id", ban.UserId.ToString());
            AddValue(insert, "@kind", (int)ban.Kind);
            AddTimestamp(insert, "@until_at", ban.UntilUtc);
            AddValue(insert, "@reason", ban.Reason);
            AddValue(insert, "@removed_by", ban.RemovedBy?.ToString());
            AddTimestamp(insert, "@removed_at", ban.RemovedAtUtc);
            await insert.ExecuteNonQueryAsync(cancellationToken);
            return true;
        }, cancellationToken);

    public async Task<bool> DeleteAsync(Guid userId, CancellationToken cancellationToken) =>
        await ExecuteAsync($"DELETE FROM {Table} WHERE user_id = @user_id",
            command => AddValue(command, "@user_id", userId.ToString()),
            cancellationToken) > 0;

    public Task<IReadOnlyList<ServerBanRecord>> ListAsync(CancellationToken cancellationToken) =>
        ReadManyAsync($"SELECT {Columns} FROM {Table} ORDER BY removed_at DESC, user_id",
            _ => { },
            Read,
            cancellationToken);

    private ServerBanRecord Read(DbDataReader reader) => new(
        Guid.Parse(reader.GetString(0)),
        (RemovalKind)Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture),
        reader.IsDBNull(2) ? null : Driver.ReadTimestamp(reader, 2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.IsDBNull(4) ? null : Guid.Parse(reader.GetString(4)),
        Driver.ReadTimestamp(reader, 5));
}

/// <summary>Invites, in <c>raindrop_invites</c> and <c>raindrop_invite_uses</c> (schema migration 2).</summary>
internal sealed class RelationalInviteStore : RelationalStore, IInviteStore
{
    public const string Table = "raindrop_invites";
    public const string UsesTable = "raindrop_invite_uses";

    private const string Columns = "invite_id, code_hash, created_by, created_at, expires_at, max_uses, uses, revoked_at";

    public RelationalInviteStore(RelationalDatabaseDriver driver, string connectionString)
        : base(driver, connectionString)
    {
    }

    public async Task InsertAsync(InviteRecord invite, CancellationToken cancellationToken) =>
        await ExecuteAsync(
            $"INSERT INTO {Table} ({Columns}) VALUES " +
            "(@invite_id, @code_hash, @created_by, @created_at, @expires_at, @max_uses, @uses, @revoked_at)",
            command =>
            {
                AddValue(command, "@invite_id", invite.InviteId.ToString());
                AddValue(command, "@code_hash", invite.CodeHash);
                AddValue(command, "@created_by", invite.CreatedBy?.ToString());
                AddTimestamp(command, "@created_at", invite.CreatedAtUtc);
                AddTimestamp(command, "@expires_at", invite.ExpiresAtUtc);
                AddValue(command, "@max_uses", invite.MaxUses);
                AddValue(command, "@uses", invite.Uses);
                AddTimestamp(command, "@revoked_at", invite.RevokedAtUtc);
            },
            cancellationToken);

    public Task<InviteRecord?> FindAsync(Guid inviteId, CancellationToken cancellationToken) =>
        FindOneAsync($"SELECT {Columns} FROM {Table} WHERE invite_id = @invite_id",
            command => AddValue(command, "@invite_id", inviteId.ToString()),
            Read,
            cancellationToken);

    public Task<IReadOnlyList<InviteRecord>> ListAsync(CancellationToken cancellationToken) =>
        ReadManyAsync($"SELECT {Columns} FROM {Table} ORDER BY created_at DESC, invite_id",
            _ => { },
            Read,
            cancellationToken);

    public async Task<bool> RevokeAsync(Guid inviteId, DateTime nowUtc, CancellationToken cancellationToken) =>
        await ExecuteAsync(
            $"UPDATE {Table} SET revoked_at = @now WHERE invite_id = @invite_id AND revoked_at IS NULL",
            command =>
            {
                AddValue(command, "@invite_id", inviteId.ToString());
                AddTimestamp(command, "@now", nowUtc);
            },
            cancellationToken) > 0;

    public Task<Guid?> TryUseAsync(string codeHash, Guid userId, DateTime nowUtc, CancellationToken cancellationToken) =>
        InTransactionAsync<Guid?>(async (connection, transaction) =>
        {
            // The whole test is in the WHERE clause of one UPDATE, so of two people racing for an
            // invite's last use exactly one changes a row.
            await using (var spend = connection.CreateCommand())
            {
                spend.Transaction = transaction;
                spend.CommandText =
                    $"UPDATE {Table} SET uses = uses + 1 " +
                    "WHERE code_hash = @code_hash AND revoked_at IS NULL " +
                    "AND (expires_at IS NULL OR expires_at > @now) " +
                    "AND (max_uses IS NULL OR uses < max_uses)";
                AddValue(spend, "@code_hash", codeHash);
                AddTimestamp(spend, "@now", nowUtc);

                if (await spend.ExecuteNonQueryAsync(cancellationToken) != 1)
                    return null;
            }

            Guid inviteId;
            await using (var find = connection.CreateCommand())
            {
                find.Transaction = transaction;
                find.CommandText = $"SELECT invite_id FROM {Table} WHERE code_hash = @code_hash";
                AddValue(find, "@code_hash", codeHash);
                inviteId = Guid.Parse((string)(await find.ExecuteScalarAsync(cancellationToken))!);
            }

            // The same account may join with one invite twice (erased, then back): the latest use is kept.
            await using (var forget = connection.CreateCommand())
            {
                forget.Transaction = transaction;
                forget.CommandText = $"DELETE FROM {UsesTable} WHERE invite_id = @invite_id AND user_id = @user_id";
                AddValue(forget, "@invite_id", inviteId.ToString());
                AddValue(forget, "@user_id", userId.ToString());
                await forget.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var record = connection.CreateCommand())
            {
                record.Transaction = transaction;
                record.CommandText =
                    $"INSERT INTO {UsesTable} (invite_id, user_id, used_at) VALUES (@invite_id, @user_id, @used_at)";
                AddValue(record, "@invite_id", inviteId.ToString());
                AddValue(record, "@user_id", userId.ToString());
                AddTimestamp(record, "@used_at", nowUtc);
                await record.ExecuteNonQueryAsync(cancellationToken);
            }

            return inviteId;
        }, cancellationToken);

    private InviteRecord Read(DbDataReader reader) => new(
        Guid.Parse(reader.GetString(0)),
        reader.GetString(1),
        reader.IsDBNull(2) ? null : Guid.Parse(reader.GetString(2)),
        Driver.ReadTimestamp(reader, 3),
        reader.IsDBNull(4) ? null : Driver.ReadTimestamp(reader, 4),
        reader.IsDBNull(5) ? null : Convert.ToInt32(reader.GetValue(5), CultureInfo.InvariantCulture),
        Convert.ToInt32(reader.GetValue(6), CultureInfo.InvariantCulture),
        reader.IsDBNull(7) ? null : Driver.ReadTimestamp(reader, 7));
}
