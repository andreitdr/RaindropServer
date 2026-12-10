using RaindropServer.E2ee;
using RaindropServer.Roles;
using RaindropServer.Users;

namespace RaindropServer.Channels.Text;

/// <summary>
/// What everything encrypted that a member posts in a text channel has to pass, a message or an update to
/// one alike. The server checks what it can see without reading it: that it is an MLS application message
/// for this channel's group, sent in the group's current epoch or one of the last few, from a session
/// bound to one of the author's devices that is not kept out of the group.
/// </summary>
internal sealed class EncryptedMessageGate(IMlsGroupStore groups, ChannelOptions options)
{
    /// <summary>Refuses <paramref name="message"/>, or answers the device it came from and the epoch it was sent in.</summary>
    public async Task<(Guid DeviceId, long Epoch)> CheckAsync(
        UserSession session, ChannelAccess access, byte[]? message, CancellationToken cancellationToken)
    {
        access.Permissions.Require(Permission.SendMessages, "post in this channel");

        if (session.DeviceId is not { } deviceId)
            throw ApiException.Forbidden("device_required",
                "Encrypted messages are sent from a session bound to one of your devices.");

        if (message is not { Length: > 0 } || message.Length > options.MaximumEncryptedMessageBytes)
            throw ApiException.BadRequest("message_too_long",
                $"An encrypted message may be at most {options.MaximumEncryptedMessageBytes} bytes.");

        var channelId = access.Channel.ChannelId;
        var envelope = MlsFraming.Parse(message);
        if (envelope.WireFormat != MlsWireFormat.PrivateMessage || envelope.ContentType != MlsContentType.Application)
            throw ApiException.BadRequest("invalid_mls_message", "That is not an encrypted MLS application message.");
        var group = await groups.FindAsync(channelId, cancellationToken);
        var generation = group?.Generation ?? await groups.GenerationAsync(channelId, cancellationToken);
        if (envelope.GroupId is null
            || !envelope.GroupId.AsSpan().SequenceEqual(MlsFraming.GroupIdFor(channelId, generation)))
            throw ApiException.BadRequest("wrong_group",
                "That message is for a different channel's group, or another generation of this one's.");
        if (group is null)
            throw ApiException.NotFound("group_not_found", "This channel has no encryption group yet.");
        if (await groups.IsBannedAsync(channelId, session.UserId, deviceId, cancellationToken))
            throw ApiException.Forbidden("not_allowed_in_group", "This device is kept out of this channel's group.");
        var epoch = (long)envelope.Epoch;
        if (epoch > group.Epoch || epoch < group.Epoch - options.MaximumPastEpochs)
            throw ApiException.Conflict("stale_epoch",
                $"The channel's group is at epoch {group.Epoch}; catch up and encrypt again.");

        return (deviceId, epoch);
    }
}

/// <summary>The time messages and their updates are stamped with.</summary>
internal static class MessageClock
{
    /// <summary>
    /// Now, to the microsecond: the finest a timestamp survives in every supported database (PostgreSQL
    /// keeps no more), so a message's time reads back from the store exactly as it went out in its
    /// event — which read markers and cursors, compared against both, depend on.
    /// </summary>
    public static DateTime Now(TimeProvider time)
    {
        var now = time.GetUtcNow().UtcDateTime;
        return new DateTime(now.Ticks - now.Ticks % (TimeSpan.TicksPerMillisecond / 1000), DateTimeKind.Utc);
    }
}
