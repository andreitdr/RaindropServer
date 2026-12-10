using System.Data.Common;
using RaindropServer.Channels.Text;

namespace RaindropServer.Data.Relational;

/// <summary>The <see cref="IMessageUpdateStore"/> every SQL driver shares (schema migration 4).</summary>
internal sealed class RelationalMessageUpdateStore : RelationalStore, IMessageUpdateStore
{
    public const string Table = "raindrop_message_updates";

    private const string Columns = "update_id, message_id, channel_id, author_id, device_id, epoch, ciphertext, sent_at, expires_at";

    /// <summary>How many ids one query names, well under the fewest parameters any of the databases allows.</summary>
    private const int IdsPerQuery = 500;

    public RelationalMessageUpdateStore(RelationalDatabaseDriver driver, string connectionString)
        : base(driver, connectionString)
    {
    }

    public Task<MessageUpdateRecord?> FindAsync(Guid updateId, CancellationToken cancellationToken) =>
        FindOneAsync($"SELECT {Columns} FROM {Table} WHERE update_id = @update_id",
            command => AddValue(command, "@update_id", updateId.ToString()), Read, cancellationToken);

    public Task InsertAsync(MessageUpdateRecord update, CancellationToken cancellationToken) =>
        ExecuteAsync(
            $"""
             INSERT INTO {Table} ({Columns})
             VALUES (@update_id, @message_id, @channel_id, @author_id, @device_id, @epoch, @ciphertext, @sent_at, @expires_at)
             """,
            command =>
            {
                AddValue(command, "@update_id", update.UpdateId.ToString());
                AddValue(command, "@message_id", update.MessageId.ToString());
                AddValue(command, "@channel_id", update.ChannelId.ToString());
                AddValue(command, "@author_id", update.AuthorId.ToString());
                AddValue(command, "@device_id", update.SenderDeviceId.ToString());
                AddValue(command, "@epoch", update.Epoch);
                AddBytes(command, "@ciphertext", update.Ciphertext);
                AddTimestamp(command, "@sent_at", update.SentAtUtc);
                AddTimestamp(command, "@expires_at", update.ExpiresAtUtc);
            },
            cancellationToken);

    public async Task<bool> DeleteAsync(Guid updateId, CancellationToken cancellationToken) =>
        await DeleteWhereAsync("update_id", updateId, cancellationToken) > 0;

    public async Task<IReadOnlyList<MessageUpdateRecord>> ListForMessagesAsync(
        IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken)
    {
        var updates = new List<MessageUpdateRecord>();

        foreach (var ids in messageIds.Distinct().Chunk(IdsPerQuery))
        {
            var parameters = string.Join(", ", ids.Select((_, index) => $"@m{index}"));
            updates.AddRange(await ReadManyAsync(
                $"SELECT {Columns} FROM {Table} WHERE message_id IN ({parameters}) ORDER BY sent_at, update_id",
                command =>
                {
                    for (var index = 0; index < ids.Length; index++)
                        AddValue(command, $"@m{index}", ids[index].ToString());
                },
                Read,
                cancellationToken));
        }

        return updates;
    }

    public Task<IReadOnlyList<MessageUpdateRecord>> ReadChannelAsync(
        Guid channelId, MessageCursor? before, int limit, CancellationToken cancellationToken)
    {
        var older = before is null
            ? ""
            : "AND (sent_at < @before_at OR (sent_at = @before_at AND update_id < @before_id)) ";

        return ReadManyAsync(
            Driver.ApplyRowLimit(
                $"SELECT {Columns} FROM {Table} WHERE channel_id = @channel_id {older}ORDER BY sent_at DESC, update_id DESC", "@limit"),
            command =>
            {
                AddValue(command, "@channel_id", channelId.ToString());

                if (before is { } cursor)
                {
                    AddTimestamp(command, "@before_at", cursor.SentAtUtc);
                    AddValue(command, "@before_id", cursor.MessageId.ToString());
                }

                AddValue(command, "@limit", limit);
            },
            Read,
            cancellationToken);
    }

    public Task DeleteForMessageAsync(Guid messageId, CancellationToken cancellationToken) =>
        DeleteWhereAsync("message_id", messageId, cancellationToken);

    public Task DeleteForChannelAsync(Guid channelId, CancellationToken cancellationToken) =>
        DeleteWhereAsync("channel_id", channelId, cancellationToken);

    private Task<int> DeleteWhereAsync(string column, Guid id, CancellationToken cancellationToken) =>
        ExecuteAsync($"DELETE FROM {Table} WHERE {column} = @id",
            command => AddValue(command, "@id", id.ToString()), cancellationToken);

    private MessageUpdateRecord Read(DbDataReader reader) => new(
        Guid.Parse(reader.GetString(0)),
        Guid.Parse(reader.GetString(1)),
        Guid.Parse(reader.GetString(2)),
        Guid.Parse(reader.GetString(3)),
        Guid.Parse(reader.GetString(4)),
        reader.GetInt64(5),
        reader.GetFieldValue<byte[]>(6),
        Driver.ReadTimestamp(reader, 7),
        reader.IsDBNull(8) ? null : Driver.ReadTimestamp(reader, 8));
}
