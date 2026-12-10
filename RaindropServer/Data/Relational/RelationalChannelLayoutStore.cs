using System.Data.Common;
using RaindropServer.Channels;

namespace RaindropServer.Data.Relational;

/// <summary>The <see cref="IChannelLayoutStore"/> every SQL driver shares (schema migration 6).</summary>
internal sealed class RelationalChannelLayoutStore : RelationalStore, IChannelLayoutStore
{
    public const string Table = "raindrop_channel_categories";

    private const string Columns = "category_id, name, sort_order, created_at";

    public RelationalChannelLayoutStore(RelationalDatabaseDriver driver, string connectionString)
        : base(driver, connectionString)
    {
    }

    public Task<IReadOnlyList<ChannelCategoryRecord>> ListCategoriesAsync(CancellationToken cancellationToken) =>
        ReadManyAsync($"SELECT {Columns} FROM {Table} ORDER BY sort_order, name", _ => { }, Read, cancellationToken);

    public Task InsertCategoryAsync(ChannelCategoryRecord category, CancellationToken cancellationToken) =>
        ExecuteAsync($"INSERT INTO {Table} ({Columns}) VALUES (@category_id, @name, @sort_order, @created_at)",
            command =>
            {
                AddValue(command, "@category_id", category.CategoryId.ToString());
                AddValue(command, "@name", category.Name);
                AddValue(command, "@sort_order", category.Position);
                AddTimestamp(command, "@created_at", category.CreatedAtUtc);
            },
            cancellationToken);

    public async Task<bool> RenameCategoryAsync(Guid categoryId, string name, CancellationToken cancellationToken) =>
        await ExecuteAsync($"UPDATE {Table} SET name = @name WHERE category_id = @category_id",
            command =>
            {
                AddValue(command, "@name", name);
                AddValue(command, "@category_id", categoryId.ToString());
            },
            cancellationToken) > 0;

    public Task<bool> DeleteCategoryAsync(Guid categoryId, CancellationToken cancellationToken) =>
        InTransactionAsync(async (connection, transaction) =>
        {
            await RunAsync(connection, transaction,
                $"UPDATE {RelationalChannelStore.Table} SET category_id = NULL WHERE category_id = @category_id",
                command => AddValue(command, "@category_id", categoryId.ToString()), cancellationToken);
            return await RunAsync(connection, transaction, $"DELETE FROM {Table} WHERE category_id = @category_id",
                command => AddValue(command, "@category_id", categoryId.ToString()), cancellationToken) > 0;
        }, cancellationToken);

    public Task ArrangeAsync(
        IReadOnlyList<ChannelPlacement> channels, IReadOnlyList<CategoryPlacement> categories,
        CancellationToken cancellationToken) =>
        InTransactionAsync(async (connection, transaction) =>
        {
            foreach (var category in categories)
            {
                await RunAsync(connection, transaction,
                    $"UPDATE {Table} SET sort_order = @sort_order WHERE category_id = @category_id",
                    command =>
                    {
                        AddValue(command, "@sort_order", category.Position);
                        AddValue(command, "@category_id", category.CategoryId.ToString());
                    },
                    cancellationToken);
            }

            foreach (var channel in channels)
            {
                // A category removed meanwhile leaves the channel in none, rather than in one nobody can see.
                await RunAsync(connection, transaction,
                    $"""
                     UPDATE {RelationalChannelStore.Table} SET sort_order = @sort_order,
                         category_id = (SELECT category_id FROM {Table} WHERE category_id = @category_id)
                     WHERE channel_id = @channel_id
                     """,
                    command =>
                    {
                        AddValue(command, "@sort_order", channel.Position);
                        AddValue(command, "@category_id", channel.CategoryId?.ToString());
                        AddValue(command, "@channel_id", channel.ChannelId.ToString());
                    },
                    cancellationToken);
            }

            return true;
        }, cancellationToken);

    private static async Task<int> RunAsync(
        DbConnection connection, DbTransaction transaction, string sql, Action<DbCommand> bind,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        bind(command);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private ChannelCategoryRecord Read(DbDataReader reader) => new(
        Guid.Parse(reader.GetString(0)),
        reader.GetString(1),
        reader.GetInt32(2),
        Driver.ReadTimestamp(reader, 3));
}
