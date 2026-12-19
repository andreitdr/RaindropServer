using Microsoft.Extensions.Hosting;
using RaindropServer.Roles;
using RaindropServer.Users;

namespace RaindropServer.Channels.Text;

/// <summary>
/// Disappearing messages: a text channel can make its messages go a while after they are sent. Every message
/// sent while the timer is on carries its <see cref="TextMessageRecord.ExpiresAtUtc"/>, and
/// <see cref="DisappearingMessageSweeper"/> removes it then, with its updates, files and pin. Clients erase
/// their own copies by the same time.
/// </summary>
/// <remarks>
/// Only encrypted messages can disappear: deleted plaintext is archived for the server's owner, so
/// <see cref="TextChannelService"/> refuses plaintext where the timer is on. Reports made about a message are
/// kept: what a reporter revealed is theirs to give the administrators.
/// </remarks>
public sealed class DisappearingMessageService
{
    /// <summary>The lengths a channel's timer can be set to, in seconds: a day, a week, four weeks.</summary>
    public static readonly IReadOnlySet<int> AllowedSeconds = new HashSet<int> { 86_400, 604_800, 2_419_200 };

    private readonly ChannelService _channels;
    private readonly IChannelStore _store;

    public DisappearingMessageService(ChannelService channels, IChannelStore store)
    {
        _channels = channels;
        _store = store;
    }

    /// <summary>
    /// Sets how long messages sent in a text channel from now on last, or stops them disappearing with 0. Needs
    /// <see cref="Permission.ManageMessages"/> there, or, in a direct channel, being one of its two members.
    /// </summary>
    public async Task<ChannelSummary> SetAsync(
        UserSession session, Guid channelId, int seconds, CancellationToken cancellationToken)
    {
        if (seconds != 0 && !AllowedSeconds.Contains(seconds))
            throw ApiException.BadRequest("invalid_disappearing_time",
                "Messages can disappear after a day, a week or four weeks.");

        var access = await _channels.ResolveAsync(session.UserId, channelId, ChannelType.Text, cancellationToken);
        if (!access.Channel.IsDirect)
            access.Permissions.Require(Permission.ManageMessages, "make messages here disappear");

        int? value = seconds == 0 ? null : seconds;
        if (!await _store.SetDisappearAfterAsync(access.Channel.ChannelId, value, cancellationToken))
            throw ApiException.NotFound("channel_not_found", "There is no such channel.");

        var updated = await _store.FindByIdAsync(access.Channel.ChannelId, cancellationToken)
            ?? access.Channel with { DisappearAfterSeconds = value };
        await _channels.PublishChannelAsync(ChannelLayoutService.ChannelUpdated, updated);
        return ChannelService.ToSummary(updated, access.Permissions);
    }
}

/// <summary>
/// Removes messages whose time is up, every <see cref="Interval"/>: each one's updates, files and pin go through
/// the same <see cref="IMessageDeletionListener"/>s a deletion does, and then the row itself, leaving no
/// tombstone.
/// </summary>
public sealed class DisappearingMessageSweeper : BackgroundService
{
    /// <summary>How many expired messages one pass removes before looking again.</summary>
    private const int Batch = 200;

    /// <summary>How often the sweep runs.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    private readonly ITextMessageStore _messages;
    private readonly IChannelStore _channels;
    private readonly IReadOnlyList<IMessageDeletionListener> _listeners;
    private readonly TimeProvider _time;

    public DisappearingMessageSweeper(
        ITextMessageStore messages,
        IChannelStore channels,
        IEnumerable<IMessageDeletionListener> listeners,
        TimeProvider? time = null)
    {
        _messages = messages;
        _channels = channels;
        _listeners = listeners.ToList();
        _time = time ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, _time);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // The next pass tries again; a message whose time is up is never shown by a client anyway.
                Console.Error.WriteLine($"[raindrop] removing disappearing messages failed: {ex.Message}");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                    return;
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>Removes every message whose time is up. Returns how many went.</summary>
    public async Task<int> SweepAsync(CancellationToken cancellationToken)
    {
        var removed = 0;
        while (true)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            var expired = await _messages.FindExpiredAsync(now, Batch, cancellationToken);
            if (expired.Count == 0)
                return removed;

            var channels = new Dictionary<Guid, ChannelRecord?>();
            foreach (var message in expired)
            {
                if (!channels.TryGetValue(message.ChannelId, out var channel))
                    channels[message.ChannelId] = channel = await _channels.FindByIdAsync(message.ChannelId, cancellationToken);

                // A channel deleted meanwhile took its messages' updates, files and pins with it.
                if (channel is null || message.IsDeleted)
                    continue;

                var deletion = new MessageDeletion(message, channel, Guid.Empty, now);
                foreach (var listener in _listeners)
                    await listener.OnMessageDeletingAsync(deletion, cancellationToken);
            }

            // Tombstones go too: a disappeared message leaves nothing behind. Updates of one deleted before
            // its time went with the deletion.
            removed += await _messages.RemoveAsync(expired.Select(m => m.MessageId).ToList(), cancellationToken);
            if (expired.Count < Batch)
                return removed;
        }
    }
}
