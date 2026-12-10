using System.Data.Common;
using RaindropServer.Members;

namespace RaindropServer.Data.Relational;

/// <summary>The <see cref="IMemberProfileStore"/> every SQL driver shares (schema migration 8).</summary>
internal sealed class RelationalMemberProfileStore : RelationalStore, IMemberProfileStore
{
    public const string Table = "raindrop_member_profiles";

    public RelationalMemberProfileStore(RelationalDatabaseDriver driver, string connectionString)
        : base(driver, connectionString)
    {
    }

    public async Task PutAsync(MemberProfileRecord profile, CancellationToken cancellationToken)
    {
        void Bind(DbCommand command)
        {
            AddValue(command, "@user_id", profile.UserId.ToString());
            AddBytes(command, "@profile", profile.SealedProfile);
            AddTimestamp(command, "@updated_at", profile.UpdatedAt);
        }

        var update = $"UPDATE {Table} SET sealed_profile = @profile, updated_at = @updated_at WHERE user_id = @user_id";

        // Update-then-insert rather than a dialect's upsert, to stay inside the SQL all three share.
        if (await ExecuteAsync(update, Bind, cancellationToken) > 0)
            return;

        try
        {
            await ExecuteAsync(
                $"INSERT INTO {Table} (user_id, sealed_profile, updated_at) VALUES (@user_id, @profile, @updated_at)",
                Bind, cancellationToken);
        }
        catch (DbException)
        {
            // Another device of the same member inserted first; this one is the newer and wins.
            if (await ExecuteAsync(update, Bind, cancellationToken) == 0)
                throw;
        }
    }

    public async Task<bool> DeleteAsync(Guid userId, CancellationToken cancellationToken) =>
        await ExecuteAsync($"DELETE FROM {Table} WHERE user_id = @user_id",
            command => AddValue(command, "@user_id", userId.ToString()), cancellationToken) > 0;

    public async Task<IReadOnlyList<MemberProfileRecord>> FindAsync(
        IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken)
    {
        if (userIds.Count == 0)
            return [];

        var ids = userIds.Distinct().ToList();
        var parameters = string.Join(", ", ids.Select((_, index) => $"@u{index}"));
        return await ReadManyAsync(
            $"SELECT user_id, sealed_profile, updated_at FROM {Table} WHERE user_id IN ({parameters}) ORDER BY user_id",
            command =>
            {
                for (var index = 0; index < ids.Count; index++)
                    AddValue(command, $"@u{index}", ids[index].ToString());
            },
            reader => new MemberProfileRecord(
                Guid.Parse(reader.GetString(0)),
                reader.GetFieldValue<byte[]>(1),
                Driver.ReadTimestamp(reader, 2)),
            cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, DateTime>> ListUpdatedAsync(CancellationToken cancellationToken)
    {
        var rows = await ReadManyAsync($"SELECT user_id, updated_at FROM {Table}",
            _ => { },
            reader => (UserId: Guid.Parse(reader.GetString(0)), UpdatedAt: Driver.ReadTimestamp(reader, 1)),
            cancellationToken);
        return rows.ToDictionary(row => row.UserId, row => row.UpdatedAt);
    }
}
