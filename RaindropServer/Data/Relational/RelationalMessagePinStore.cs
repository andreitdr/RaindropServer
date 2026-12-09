using System.Data.Common;
using RaindropServer.Channels.Text;

namespace RaindropServer.Data.Relational;

/// <summary>The <see cref="IMessagePinStore"/> every SQL driver shares (schema migration 4).</summary>
internal sealed class RelationalMessagePinStore : RelationalStore, IMessagePinStore
{
    public const string Table = "raindrop_message_pins";

    private const string Columns = "message_id, channel_id, pinned_by, pinned_at";

    public RelationalMessagePinStore(RelationalDatabaseDriver driver, string connectionString)
        : base(driver, connectionString)
    {
    }

    public async Task<MessagePinRecord?> PinAsync(MessagePinRecord pin, int limit, CancellationToken cancellationToken)
    {
        // One statement, so the limit and the "already pinned" check are taken together. Two pins racing for
        // the last place can both get in on a database that reads before it locks; the limit is there to keep
        // the list small, which one over does not undo.
        try
        {
            await ExecuteAsync(
                $"""
                 INSERT INTO {Table} ({Columns})
                 SELECT @message_id, @channel_id, @pinned_by, @pinned_at
                 WHERE NOT EXISTS (SELECT 1 FROM {Table} WHERE message_id = @message_id)
                   AND (SELECT COUNT(*) FROM {Table} WHERE channel_id = @channel_id) < @limit
                 """,
                command =>
                {
                    AddValue(command, "@message_id", pin.MessageId.ToString());
                    AddValue(command, "@channel_id", pin.ChannelId.ToString());
                    AddValue(command, "@pinned_by", pin.PinnedBy.ToString());
                    AddTimestamp(command, "@pinned_at", pin.PinnedAtUtc);
                    AddValue(command, "@limit", limit);
                },
                cancellationToken);
        }
        catch (DbException)
        {
            // The same message pinned at the same moment by somebody else: theirs stands.
            if (await FindAsync(pin.MessageId, cancellationToken) is null)
                throw;
        }

        return await FindAsync(pin.MessageId, cancellationToken);
    }

    public async Task<bool> UnpinAsync(Guid messageId, CancellationToken cancellationToken) =>
        await ExecuteAsync($"DELETE FROM {Table} WHERE message_id = @id",
            command => AddValue(command, "@id", messageId.ToString()), cancellationToken) > 0;

    public Task<IReadOnlyList<MessagePinRecord>> ListAsync(Guid channelId, CancellationToken cancellationToken) =>
        ReadManyAsync($"SELECT {Columns} FROM {Table} WHERE channel_id = @id ORDER BY pinned_at DESC, message_id DESC",
            command => AddValue(command, "@id", channelId.ToString()), Read, cancellationToken);

    public Task DeleteForChannelAsync(Guid channelId, CancellationToken cancellationToken) =>
        ExecuteAsync($"DELETE FROM {Table} WHERE channel_id = @id",
            command => AddValue(command, "@id", channelId.ToString()), cancellationToken);

    private Task<MessagePinRecord?> FindAsync(Guid messageId, CancellationToken cancellationToken) =>
        FindOneAsync($"SELECT {Columns} FROM {Table} WHERE message_id = @id",
            command => AddValue(command, "@id", messageId.ToString()), Read, cancellationToken);

    private MessagePinRecord Read(DbDataReader reader) => new(
        Guid.Parse(reader.GetString(0)),
        Guid.Parse(reader.GetString(1)),
        Guid.Parse(reader.GetString(2)),
        Driver.ReadTimestamp(reader, 3));
}
