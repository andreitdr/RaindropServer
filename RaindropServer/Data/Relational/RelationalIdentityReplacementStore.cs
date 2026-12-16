using System.Data.Common;
using RaindropServer.E2ee;

namespace RaindropServer.Data.Relational;

/// <summary>The <see cref="IIdentityReplacementStore"/> every SQL driver shares.</summary>
internal sealed class RelationalIdentityReplacementStore : RelationalStore, IIdentityReplacementStore
{
    public const string AuthorityTable = "raindrop_recovery_authorities";
    public const string DisplacedTable = "raindrop_displaced_authenticators";
    private const string AuthorityColumns = "user_id, lookup_id, public_key, sealed_key, created_at";

    public RelationalIdentityReplacementStore(RelationalDatabaseDriver driver, string connectionString)
        : base(driver, connectionString)
    {
    }

    public Task<RecoveryAuthorityRecord?> FindAuthorityAsync(Guid userId, CancellationToken cancellationToken) =>
        FindOneAsync($"SELECT {AuthorityColumns} FROM {AuthorityTable} WHERE user_id = @user_id",
            command => AddValue(command, "@user_id", userId.ToString()), ReadAuthority, cancellationToken);

    public Task<RecoveryAuthorityRecord?> FindAuthorityByLookupAsync(string lookupId, CancellationToken cancellationToken) =>
        FindOneAsync($"SELECT {AuthorityColumns} FROM {AuthorityTable} WHERE lookup_id = @lookup_id",
            command => AddValue(command, "@lookup_id", lookupId), ReadAuthority, cancellationToken);

    public async Task<bool> TryAddAuthorityAsync(RecoveryAuthorityRecord authority, CancellationToken cancellationToken)
    {
        if (await TakenAsync(authority, cancellationToken))
            return false;

        try
        {
            await ExecuteAsync(
                $"INSERT INTO {AuthorityTable} ({AuthorityColumns}) " +
                "VALUES (@user_id, @lookup_id, @public_key, @sealed_key, @created_at)",
                command => BindAuthority(command, authority), cancellationToken);
            return true;
        }
        catch (DbException)
        {
            if (await TakenAsync(authority, cancellationToken))
                return false;
            throw;
        }
    }

    public async Task<bool> TryRotateAuthorityAsync(
        byte[] currentKey, RecoveryAuthorityRecord next, CancellationToken cancellationToken)
    {
        try
        {
            return await ExecuteAsync(
                $"UPDATE {AuthorityTable} SET lookup_id = @lookup_id, public_key = @public_key, " +
                "sealed_key = @sealed_key, created_at = @created_at " +
                "WHERE user_id = @user_id AND public_key = @current",
                command =>
                {
                    BindAuthority(command, next);
                    AddBytes(command, "@current", currentKey);
                }, cancellationToken) > 0;
        }
        catch (DbException)
        {
            if (await FindAuthorityByLookupAsync(next.Authority.LookupId, cancellationToken) is not null)
                return false;
            throw;
        }
    }

    public Task<IReadOnlyList<DisplacedAuthenticatorRecord>> ListDisplacedAsync(Guid userId, CancellationToken cancellationToken) =>
        ReadManyAsync(
            $"SELECT user_id, secret, backup_codes, last_step, created_at, displaced_at FROM {DisplacedTable} " +
            "WHERE user_id = @user_id ORDER BY displaced_at, entry_id",
            command => AddValue(command, "@user_id", userId.ToString()),
            reader => new DisplacedAuthenticatorRecord(
                Guid.Parse(reader.GetString(0)),
                reader.IsDBNull(1)
                    ? null
                    : new AuthenticatorRecord(
                        Guid.Parse(reader.GetString(0)),
                        reader.GetFieldValue<byte[]>(1),
                        reader.GetString(2).Split(',', StringSplitOptions.RemoveEmptyEntries),
                        reader.GetInt64(3),
                        Driver.ReadTimestamp(reader, 4)),
                Driver.ReadTimestamp(reader, 5)),
            cancellationToken);

    public Task AddDisplacedAsync(DisplacedAuthenticatorRecord displaced, CancellationToken cancellationToken) =>
        ExecuteAsync(
            $"INSERT INTO {DisplacedTable} (entry_id, user_id, secret, backup_codes, last_step, created_at, displaced_at) " +
            "VALUES (@entry_id, @user_id, @secret, @backup_codes, @last_step, @created_at, @displaced_at)",
            command =>
            {
                AddValue(command, "@entry_id", Guid.NewGuid().ToString());
                AddValue(command, "@user_id", displaced.UserId.ToString());
                AddBytes(command, "@secret", displaced.Authenticator?.Secret);
                AddValue(command, "@backup_codes", string.Join(',', displaced.Authenticator?.BackupCodeHashes ?? []));
                AddValue(command, "@last_step", displaced.Authenticator?.LastUsedStep ?? 0L);
                AddTimestamp(command, "@created_at", displaced.Authenticator?.CreatedAtUtc ?? displaced.DisplacedAtUtc);
                AddTimestamp(command, "@displaced_at", displaced.DisplacedAtUtc);
            },
            cancellationToken);

    public Task DeleteDisplacedAsync(Guid userId, DateTime beforeUtc, CancellationToken cancellationToken) =>
        ExecuteAsync($"DELETE FROM {DisplacedTable} WHERE user_id = @user_id AND displaced_at < @before",
            command =>
            {
                AddValue(command, "@user_id", userId.ToString());
                AddTimestamp(command, "@before", beforeUtc);
            },
            cancellationToken);

    public async Task DeleteAllAsync(Guid userId, CancellationToken cancellationToken)
    {
        foreach (var table in new[] { AuthorityTable, DisplacedTable })
            await ExecuteAsync($"DELETE FROM {table} WHERE user_id = @user_id",
                command => AddValue(command, "@user_id", userId.ToString()), cancellationToken);
    }

    public async Task<bool> TrySwapAsync(IdentitySwap swap, CancellationToken cancellationToken)
    {
        var userId = swap.Identity.UserId.ToString();
        try
        {
            return await InTransactionAsync(async (connection, transaction) =>
            {
                async Task<int> RunAsync(string sql, Action<DbCommand> bind)
                {
                    await using var command = connection.CreateCommand();
                    command.Transaction = transaction;
                    command.CommandText = sql;
                    AddValue(command, "@user_id", userId);
                    bind(command);
                    return await command.ExecuteNonQueryAsync(cancellationToken);
                }

                // First, because it decides: of two replacements approved by one authority, one finds it gone.
                var approved = await RunAsync(
                    $"UPDATE {AuthorityTable} SET lookup_id = @lookup_id, public_key = @public_key, " +
                    "sealed_key = @sealed_key, created_at = @created_at " +
                    "WHERE user_id = @user_id AND public_key = @current",
                    command =>
                    {
                        AddValue(command, "@lookup_id", swap.Next.Authority.LookupId);
                        AddBytes(command, "@public_key", swap.Next.Authority.PublicKey);
                        AddBytes(command, "@sealed_key", swap.Next.Authority.SealedKey);
                        AddTimestamp(command, "@created_at", swap.Next.CreatedAtUtc);
                        AddBytes(command, "@current", swap.CurrentAuthorityKey);
                    });
                if (approved == 0)
                    return false;

                var replaced = await RunAsync(
                    $"UPDATE {RelationalDeviceStore.IdentityTable} SET identity_key = @key, updated_at = @updated_at, " +
                    "reset_at = @reset_at, reset_reason = @reset_reason WHERE user_id = @user_id",
                    command =>
                    {
                        AddBytes(command, "@key", swap.Identity.IdentityKey);
                        AddTimestamp(command, "@updated_at", swap.Identity.UpdatedAtUtc);
                        AddTimestamp(command, "@reset_at", swap.Identity.ResetAtUtc);
                        AddValue(command, "@reset_reason", (int)swap.Identity.ResetReason);
                    });
                if (replaced == 0)
                    throw new InvalidOperationException("The account has no identity to replace.");

                await RunAsync(
                    $"UPDATE {RelationalDeviceStore.DeviceTable} SET revoked_at = @revoked_at " +
                    "WHERE user_id = @user_id AND revoked_at IS NULL",
                    command => AddTimestamp(command, "@revoked_at", swap.Device.CreatedAtUtc));

                await RunAsync(
                    $"INSERT INTO {RelationalDeviceStore.DeviceTable} " +
                    "(user_id, device_id, signature_key, certificate, created_at, revoked_at) " +
                    "VALUES (@user_id, @device_id, @signature_key, @certificate, @device_created_at, NULL)",
                    command =>
                    {
                        AddValue(command, "@device_id", swap.Device.DeviceId.ToString());
                        AddBytes(command, "@signature_key", swap.Device.SignatureKey);
                        AddBytes(command, "@certificate", swap.Device.Certificate);
                        AddTimestamp(command, "@device_created_at", swap.Device.CreatedAtUtc);
                    });

                foreach (var table in new[]
                         {
                             RelationalIdentityVaultStore.Table, RelationalAuthenticatorStore.Table,
                             RelationalRecoveryStore.Table, DisplacedTable
                         })
                {
                    await RunAsync($"DELETE FROM {table} WHERE user_id = @user_id", _ => { });
                }

                return true;
            }, cancellationToken);
        }
        catch (DbException)
        {
            // Rolled back. Only a taken lookup id or device id is the caller's doing.
            if (await FindAuthorityByLookupAsync(swap.Next.Authority.LookupId, cancellationToken) is not null
                || await FindOneAsync(
                    $"SELECT device_id FROM {RelationalDeviceStore.DeviceTable} WHERE user_id = @user_id AND device_id = @device_id",
                    command =>
                    {
                        AddValue(command, "@user_id", userId);
                        AddValue(command, "@device_id", swap.Device.DeviceId.ToString());
                    },
                    reader => reader.GetString(0), cancellationToken) is not null)
            {
                return false;
            }

            throw;
        }
    }

    private async Task<bool> TakenAsync(RecoveryAuthorityRecord authority, CancellationToken cancellationToken) =>
        await FindAuthorityAsync(authority.UserId, cancellationToken) is not null
        || await FindAuthorityByLookupAsync(authority.Authority.LookupId, cancellationToken) is not null;

    private void BindAuthority(DbCommand command, RecoveryAuthorityRecord record)
    {
        AddValue(command, "@user_id", record.UserId.ToString());
        AddValue(command, "@lookup_id", record.Authority.LookupId);
        AddBytes(command, "@public_key", record.Authority.PublicKey);
        AddBytes(command, "@sealed_key", record.Authority.SealedKey);
        AddTimestamp(command, "@created_at", record.CreatedAtUtc);
    }

    private RecoveryAuthorityRecord ReadAuthority(DbDataReader reader) => new(
        Guid.Parse(reader.GetString(0)),
        new RecoveryAuthority(reader.GetString(1), reader.GetFieldValue<byte[]>(2), reader.GetFieldValue<byte[]>(3)),
        Driver.ReadTimestamp(reader, 4));
}
