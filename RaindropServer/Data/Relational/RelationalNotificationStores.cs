using System.Data;
using System.Data.Common;
using RaindropServer.Notifications;

namespace RaindropServer.Data.Relational;

/// <summary>
/// The one <see cref="IReadMarkerStore"/> every SQL driver shares: named <c>@parameters</c>, no
/// dialect functions, UUIDs as text.
/// </summary>
internal sealed class RelationalReadMarkerStore : RelationalStore, IReadMarkerStore
{
    /// <summary>The table name, shared by the DDL in each driver.</summary>
    public const string Table = "raindrop_read_markers";

    private const string Columns = "user_id, channel_id, read_at, read_message_id, updated_at";

    public RelationalReadMarkerStore(RelationalDatabaseDriver driver, string connectionString)
        : base(driver, connectionString)
    {
    }

    public Task<IReadOnlyList<ReadMarkerRecord>> ListAsync(Guid userId, CancellationToken cancellationToken) =>
        ReadManyAsync($"SELECT {Columns} FROM {Table} WHERE user_id = @user_id",
            command => AddValue(command, "@user_id", userId.ToString()),
            Read,
            cancellationToken);

    public async Task<ReadMarkerChange> AdvanceAsync(ReadMarkerRecord marker, CancellationToken cancellationToken)
    {
        // Two devices marking a channel for the first time can both find no row; the second insert then
        // fails on the key, and asking again finds the first one's row to compare against.
        for (var attempt = 1; ; attempt++)
        {
            var sawNoRow = false;
            try
            {
                return await AdvanceOnceAsync(marker, () => sawNoRow = true, cancellationToken);
            }
            catch (DbException) when (sawNoRow && attempt < 3)
            {
            }
        }
    }

    private Task<ReadMarkerChange> AdvanceOnceAsync(
        ReadMarkerRecord marker, Action noRow, CancellationToken cancellationToken) =>
        // Read and written in one transaction, with the row locked as it is read (where the database
        // needs telling), so two devices marking the same channel at once cannot move it back: whichever
        // writes second waits for the first, sees its position and keeps the later one.
        InTransactionAsync(async (connection, transaction) =>
        {
            ReadMarkerRecord? current = null;

            await using (var select = Command(connection, transaction,
                             $"SELECT {Columns} FROM {Table}{Driver.LockForUpdateTableHint} " +
                             $"WHERE user_id = @user_id AND channel_id = @channel_id{Driver.LockForUpdateSuffix}"))
            {
                AddKey(select, "@user_id", marker.UserId);
                AddKey(select, "@channel_id", marker.ChannelId);

                await using var reader = await select.ExecuteReaderAsync(cancellationToken);
                if (await reader.ReadAsync(cancellationToken))
                    current = Read(reader);
            }

            if (current is not null && current.Position >= marker.Position)
                return new ReadMarkerChange(current, current);

            if (current is null)
                noRow();

            var sql = current is null
                ? $"INSERT INTO {Table} ({Columns}) VALUES (@user_id, @channel_id, @read_at, @read_message_id, @updated_at)"
                : $"UPDATE {Table} SET read_at = @read_at, read_message_id = @read_message_id, updated_at = @updated_at " +
                  "WHERE user_id = @user_id AND channel_id = @channel_id";

            await using var write = Command(connection, transaction, sql);
            AddKey(write, "@user_id", marker.UserId);
            AddKey(write, "@channel_id", marker.ChannelId);
            AddTimestamp(write, "@read_at", marker.Position.SentAtUtc);
            AddValue(write, "@read_message_id", marker.Position.MessageId?.ToString());
            AddTimestamp(write, "@updated_at", marker.UpdatedAtUtc);
            await write.ExecuteNonQueryAsync(cancellationToken);

            return new ReadMarkerChange(current, marker);
        }, cancellationToken);

    public Task DeleteChannelAsync(Guid channelId, CancellationToken cancellationToken) =>
        ExecuteAsync($"DELETE FROM {Table} WHERE channel_id = @channel_id",
            command => AddValue(command, "@channel_id", channelId.ToString()),
            cancellationToken);

    public Task DeleteUserAsync(Guid userId, CancellationToken cancellationToken) =>
        ExecuteAsync($"DELETE FROM {Table} WHERE user_id = @user_id",
            command => AddValue(command, "@user_id", userId.ToString()),
            cancellationToken);

    /// <summary>
    /// A key column's value, typed as the <c>varchar</c> the column is. SQL Server otherwise gets
    /// <c>nvarchar</c>, converts the column to compare it, and the locking read above then locks a range
    /// of keys rather than one, which deadlocks racing devices.
    /// </summary>
    private static void AddKey(DbCommand command, string name, Guid value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = DbType.AnsiString;
        parameter.Size = 36;
        parameter.Value = value.ToString();
        command.Parameters.Add(parameter);
    }

    private static DbCommand Command(DbConnection connection, DbTransaction transaction, string sql)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return command;
    }

    private ReadMarkerRecord Read(DbDataReader reader) => new(
        Guid.Parse(reader.GetString(0)),
        Guid.Parse(reader.GetString(1)),
        new MessagePosition(Driver.ReadTimestamp(reader, 2), reader.IsDBNull(3) ? null : Guid.Parse(reader.GetString(3))),
        Driver.ReadTimestamp(reader, 4));
}

/// <summary>The one <see cref="INotificationMuteStore"/> every SQL driver shares.</summary>
internal sealed class RelationalNotificationMuteStore : RelationalStore, INotificationMuteStore
{
    /// <summary>The table name, shared by the DDL in each driver.</summary>
    public const string Table = "raindrop_notification_mutes";

    public RelationalNotificationMuteStore(RelationalDatabaseDriver driver, string connectionString)
        : base(driver, connectionString)
    {
    }

    public Task<IReadOnlyList<NotificationMuteRecord>> ListAsync(Guid userId, CancellationToken cancellationToken) =>
        ReadManyAsync($"SELECT user_id, scope_id, muted_until, updated_at FROM {Table} WHERE user_id = @user_id",
            command => AddValue(command, "@user_id", userId.ToString()),
            reader => new NotificationMuteRecord(
                Guid.Parse(reader.GetString(0)),
                Guid.Parse(reader.GetString(1)),
                reader.IsDBNull(2) ? null : Driver.ReadTimestamp(reader, 2),
                Driver.ReadTimestamp(reader, 3)),
            cancellationToken);

    public Task SetAsync(NotificationMuteRecord mute, CancellationToken cancellationToken) =>
        InTransactionAsync(async (connection, transaction) =>
        {
            // Delete then insert rather than an upsert, which the three dialects spell three ways.
            foreach (var sql in new[]
                     {
                         $"DELETE FROM {Table} WHERE user_id = @user_id AND scope_id = @scope_id",
                         $"INSERT INTO {Table} (user_id, scope_id, muted_until, updated_at) " +
                         "VALUES (@user_id, @scope_id, @muted_until, @updated_at)"
                     })
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                AddValue(command, "@user_id", mute.UserId.ToString());
                AddValue(command, "@scope_id", mute.ScopeId.ToString());
                AddTimestamp(command, "@muted_until", mute.MutedUntilUtc);
                AddTimestamp(command, "@updated_at", mute.UpdatedAtUtc);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            return true;
        }, cancellationToken);

    public Task RemoveAsync(Guid userId, Guid scopeId, CancellationToken cancellationToken) =>
        ExecuteAsync($"DELETE FROM {Table} WHERE user_id = @user_id AND scope_id = @scope_id",
            command =>
            {
                AddValue(command, "@user_id", userId.ToString());
                AddValue(command, "@scope_id", scopeId.ToString());
            },
            cancellationToken);

    public Task DeleteScopeAsync(Guid scopeId, CancellationToken cancellationToken) =>
        ExecuteAsync($"DELETE FROM {Table} WHERE scope_id = @scope_id",
            command => AddValue(command, "@scope_id", scopeId.ToString()),
            cancellationToken);

    public Task DeleteUserAsync(Guid userId, CancellationToken cancellationToken) =>
        ExecuteAsync($"DELETE FROM {Table} WHERE user_id = @user_id",
            command => AddValue(command, "@user_id", userId.ToString()),
            cancellationToken);
}

/// <summary>The one <see cref="IPushTargetStore"/> every SQL driver shares.</summary>
internal sealed class RelationalPushTargetStore : RelationalStore, IPushTargetStore
{
    /// <summary>The table name, shared by the DDL in each driver.</summary>
    public const string Table = "raindrop_push_targets";

    private const string Columns = "user_id, device_id, platform, gateway_token, payload_key, tag, created_at";

    public RelationalPushTargetStore(RelationalDatabaseDriver driver, string connectionString)
        : base(driver, connectionString)
    {
    }

    public Task<IReadOnlyList<PushTargetRecord>> ListAsync(CancellationToken cancellationToken) =>
        ReadManyAsync($"SELECT {Columns} FROM {Table}", _ => { }, Read, cancellationToken);

    public Task<IReadOnlyList<PushTargetRecord>> ListAsync(Guid userId, CancellationToken cancellationToken) =>
        ReadManyAsync($"SELECT {Columns} FROM {Table} WHERE user_id = @user_id",
            command => AddValue(command, "@user_id", userId.ToString()),
            Read,
            cancellationToken);

    public Task SetAsync(PushTargetRecord target, CancellationToken cancellationToken) =>
        InTransactionAsync(async (connection, transaction) =>
        {
            foreach (var sql in new[]
                     {
                         $"DELETE FROM {Table} WHERE user_id = @user_id AND device_id = @device_id",
                         $"INSERT INTO {Table} ({Columns}) VALUES " +
                         "(@user_id, @device_id, @platform, @gateway_token, @payload_key, @tag, @created_at)"
                     })
            {
                await using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = sql;
                AddValue(command, "@user_id", target.UserId.ToString());
                AddValue(command, "@device_id", target.DeviceId.ToString());
                AddValue(command, "@platform", PlatformName(target.Platform));
                AddValue(command, "@gateway_token", target.GatewayToken);
                AddBytes(command, "@payload_key", target.PayloadKey);
                AddValue(command, "@tag", target.Tag);
                AddTimestamp(command, "@created_at", target.CreatedAtUtc);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            return true;
        }, cancellationToken);

    public Task RemoveAsync(Guid userId, Guid deviceId, CancellationToken cancellationToken) =>
        ExecuteAsync($"DELETE FROM {Table} WHERE user_id = @user_id AND device_id = @device_id",
            command =>
            {
                AddValue(command, "@user_id", userId.ToString());
                AddValue(command, "@device_id", deviceId.ToString());
            },
            cancellationToken);

    public Task DeleteUserAsync(Guid userId, CancellationToken cancellationToken) =>
        ExecuteAsync($"DELETE FROM {Table} WHERE user_id = @user_id",
            command => AddValue(command, "@user_id", userId.ToString()),
            cancellationToken);

    private static string PlatformName(PushPlatform platform) => platform switch
    {
        PushPlatform.Apns => "apns",
        PushPlatform.Fcm => "fcm",
        _ => throw new ArgumentOutOfRangeException(nameof(platform))
    };

    private PushTargetRecord Read(DbDataReader reader) => new(
        Guid.Parse(reader.GetString(0)),
        Guid.Parse(reader.GetString(1)),
        reader.GetString(2) == "apns" ? PushPlatform.Apns : PushPlatform.Fcm,
        reader.GetString(3),
        reader.GetFieldValue<byte[]>(4),
        reader.GetString(5),
        Driver.ReadTimestamp(reader, 6));
}
