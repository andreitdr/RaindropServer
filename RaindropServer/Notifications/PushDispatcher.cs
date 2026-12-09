using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using RaindropServer.Channels;
using RaindropServer.Channels.Text;
using RaindropServer.Events;
using RaindropServer.Roles;
using RaindropServer.Users;

namespace RaindropServer.Notifications;

/// <summary>
/// Pushes to phones that are not listening. Hears every message posted, queues it, and on its own
/// thread sends each device that should hear about it an encrypted push through the gateway.
/// </summary>
/// <remarks>
/// <para>
/// A device is pushed to only while it has no event stream open: one that has a stream shows the
/// message itself. Beyond that, the recipient must be able to see the channel, must not be its author,
/// and must not have muted the channel or the server.
/// </para>
/// <para>
/// A push says who wrote where, never what — the server cannot read an encrypted message anyway. It is
/// the proto3 JSON of <c>raindrop.v1.PushPayload</c>, encrypted with AES-256-GCM under the device's own
/// payload key as nonce ‖ ciphertext ‖ tag, so the gateway, Apple and Google see nothing but its size.
/// The collapse id, which they do see, is a keyed hash of the channel, different for every device.
/// </para>
/// <para>
/// Nothing here holds up the request that posted the message: the handler only queues, a full queue
/// drops (a late push is worth less than a slow server), and the queue is lost on restart.
/// </para>
/// </remarks>
public sealed class PushDispatcher : BackgroundService, IServerEventHandler<ChannelMessage>
{
    /// <summary>How many pushes are sent at once.</summary>
    private const int Parallelism = 8;

    private readonly Channel<PushWork> _queue;
    private readonly IPushTargetStore _targets;
    private readonly INotificationMuteStore _mutes;
    private readonly IChannelStore _channels;
    private readonly IUserStore _users;
    private readonly IPermissionResolver _permissions;
    private readonly IEventConnectionRegistry _connections;
    private readonly IPushGateway _gateway;
    private readonly NotificationOptions _options;
    private readonly TimeProvider _time;

    public PushDispatcher(
        IPushTargetStore targets,
        INotificationMuteStore mutes,
        IChannelStore channels,
        IUserStore users,
        IPermissionResolver permissions,
        IEventConnectionRegistry connections,
        IPushGateway gateway,
        NotificationOptions options,
        TimeProvider? time = null)
    {
        _targets = targets;
        _mutes = mutes;
        _channels = channels;
        _users = users;
        _permissions = permissions;
        _connections = connections;
        _gateway = gateway;
        _options = options;
        _time = time ?? TimeProvider.System;
        _queue = Channel.CreateBounded<PushWork>(new BoundedChannelOptions(options.MaximumPendingPushes)
        {
            FullMode = BoundedChannelFullMode.DropWrite
        });
    }

    private bool Enabled => _options.ActiveGateway is not null;

    /// <inheritdoc />
    public Task HandleAsync(ServerEvent<ChannelMessage> serverEvent, CancellationToken cancellationToken)
    {
        if (Enabled && serverEvent.Type == ServerEventTypes.MessageCreated)
            _queue.Writer.TryWrite(new PushWork(serverEvent.Data, serverEvent.Data.ChannelId, Guid.Empty, null));

        return Task.CompletedTask;
    }

    /// <summary>
    /// Asks the account's phones, except <paramref name="exceptDevice"/>, to take down what they show
    /// for a channel that was just read.
    /// </summary>
    public void EnqueueClear(Guid userId, Guid channelId, Guid? exceptDevice)
    {
        if (Enabled)
            _queue.Writer.TryWrite(new PushWork(null, channelId, userId, exceptDevice));
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var slots = new SemaphoreSlim(Parallelism);
        var running = new List<Task>();

        try
        {
            await foreach (var work in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                await slots.WaitAsync(stoppingToken);
                running.RemoveAll(task => task.IsCompleted);
                running.Add(Task.Run(async () =>
                {
                    try
                    {
                        await ProcessAsync(work, stoppingToken);
                    }
                    finally
                    {
                        slots.Release();
                    }
                }, CancellationToken.None));
            }
        }
        catch (OperationCanceledException)
        {
        }

        await Task.WhenAll(running);
    }

    /// <summary>Sends what one piece of work calls for. Public so tests can drive it without the queue.</summary>
    public async Task ProcessAsync(PushWork work, CancellationToken cancellationToken)
    {
        try
        {
            if (work.Message is { } message)
                await PushMessageAsync(message, cancellationToken);
            else
                await PushClearAsync(work, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            Console.Error.WriteLine($"[raindrop] Pushing failed: {ex.Message}");
        }
    }

    private async Task PushMessageAsync(ChannelMessage message, CancellationToken cancellationToken)
    {
        var channel = await _channels.FindByIdAsync(message.ChannelId, cancellationToken);
        if (channel is null)
            return;

        var author = await _users.FindByIdAsync(message.AuthorId, cancellationToken);
        var authorName = author?.Username ?? "Someone";
        var now = _time.GetUtcNow().UtcDateTime;

        foreach (var recipient in (await _targets.ListAsync(cancellationToken)).GroupBy(target => target.UserId))
        {
            if (recipient.Key == message.AuthorId)
                continue;

            if (!(await _permissions.GetAsync(recipient.Key, channel, cancellationToken)).Allows(Permission.ViewChannel))
                continue;

            var muted = (await _mutes.ListAsync(recipient.Key, cancellationToken))
                .Any(mute => mute.IsActive(now) && (mute.ScopeId == NotificationScope.Server || mute.ScopeId == channel.ChannelId));
            if (muted)
                continue;

            foreach (var target in recipient)
            {
                if (_connections.HasDeviceConnection(target.UserId, target.DeviceId))
                    continue;

                var payload = MessagePayload(target.Tag, channel, message, authorName);
                await SendAsync(target, payload, PushKind.Message, channel.ChannelId, cancellationToken);
            }
        }
    }

    private async Task PushClearAsync(PushWork work, CancellationToken cancellationToken)
    {
        foreach (var target in await _targets.ListAsync(work.UserId, cancellationToken))
        {
            if (target.DeviceId == work.ExceptDevice || _connections.HasDeviceConnection(target.UserId, target.DeviceId))
                continue;

            await SendAsync(target, ClearPayload(target.Tag, work.ChannelId), PushKind.Clear, work.ChannelId, cancellationToken);
        }
    }

    private async Task SendAsync(
        PushTargetRecord target, byte[] plaintext, PushKind kind, Guid channelId, CancellationToken cancellationToken)
    {
        var sealedPayload = Seal(target.PayloadKey, plaintext);
        var collapseId = CollapseId(target.PayloadKey, channelId);

        for (var attempt = 1; attempt <= _options.PushAttempts; attempt++)
        {
            switch (await _gateway.SendAsync(target, sealedPayload, collapseId, kind, cancellationToken))
            {
                case PushResult.Delivered:
                    return;

                case PushResult.Gone:
                    await _targets.RemoveAsync(target.UserId, target.DeviceId, cancellationToken);
                    return;

                case PushResult.Failed when attempt < _options.PushAttempts:
                    await Task.Delay(TimeSpan.FromSeconds(attempt), _time, cancellationToken);
                    break;
            }
        }
    }

    // ── The payload ──────────────────────────────────────────────────────────

    /// <summary>AES-256-GCM under the device's key, as nonce (12) ‖ ciphertext ‖ tag (16).</summary>
    public static byte[] Seal(byte[] key, byte[] plaintext)
    {
        var sealedPayload = new byte[12 + plaintext.Length + 16];
        var nonce = sealedPayload.AsSpan(0, 12);
        RandomNumberGenerator.Fill(nonce);

        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plaintext, sealedPayload.AsSpan(12, plaintext.Length), sealedPayload.AsSpan(12 + plaintext.Length));

        return sealedPayload;
    }

    /// <summary>
    /// What Apple and Google group a channel's pushes by: a hash keyed with the device's own key, so it
    /// names the channel to nobody and cannot be matched between two devices.
    /// </summary>
    public static string CollapseId(byte[] key, Guid channelId)
    {
        var mac = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"raindrop/push-collapse/v1\n{channelId:D}"));
        return Base64Url.EncodeToString(mac.AsSpan(0, 16));
    }

    private static byte[] MessagePayload(string tag, ChannelRecord channel, ChannelMessage message, string authorName) =>
        Json(writer =>
        {
            writer.WriteStartObject("message");
            writer.WriteString("channelId", channel.ChannelId.ToString("D"));
            writer.WriteString("channelName", channel.Name);
            writer.WriteString("messageId", message.MessageId.ToString("D"));
            writer.WriteString("authorId", message.AuthorId.ToString("D"));
            writer.WriteString("authorName", authorName);
            writer.WriteString("sentAt", Rfc3339(message.SentAtUtc));
            if (channel.IsDirect)
                writer.WriteBoolean("direct", true);
            writer.WriteEndObject();
            writer.WriteString("tag", tag);
        });

    private static byte[] ClearPayload(string tag, Guid channelId) =>
        Json(writer =>
        {
            writer.WriteStartObject("clear");
            writer.WriteString("channelId", channelId.ToString("D"));
            writer.WriteEndObject();
            writer.WriteString("tag", tag);
        });

    private static byte[] Json(Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            write(writer);
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    /// <summary>The proto3 JSON form of a Timestamp: UTC, "Z", with millisecond precision.</summary>
    private static string Rfc3339(DateTime utc) =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>One thing to push: a message to everyone who should hear of it, or a channel's clear to one account.</summary>
/// <param name="Message">The message, for a message push; null for a clear.</param>
/// <param name="ChannelId">The channel either is about.</param>
/// <param name="UserId">For a clear, the account whose devices to clear.</param>
/// <param name="ExceptDevice">For a clear, the device that did the reading, which needs no push.</param>
public sealed record PushWork(ChannelMessage? Message, Guid ChannelId, Guid UserId, Guid? ExceptDevice);
