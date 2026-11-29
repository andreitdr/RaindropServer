namespace RaindropServer.Notifications;

/// <summary>
/// A place in a channel's timeline, in the timeline's own order: by <see cref="SentAtUtc"/>, then by
/// the message id as text — the order history is paged in, so a marker and a cursor never disagree.
/// </summary>
/// <param name="SentAtUtc">When the message at this place was accepted.</param>
/// <param name="MessageId">
/// That message; null for a place no message set — the floor an account starts from, which sorts
/// before every message sent at the same instant.
/// </param>
public readonly record struct MessagePosition(DateTime SentAtUtc, Guid? MessageId) : IComparable<MessagePosition>
{
    /// <inheritdoc />
    public int CompareTo(MessagePosition other)
    {
        var byTime = SentAtUtc.CompareTo(other.SentAtUtc);
        if (byTime != 0)
            return byTime;

        return string.CompareOrdinal(MessageId?.ToString("D") ?? "", other.MessageId?.ToString("D") ?? "");
    }

    public static bool operator >(MessagePosition left, MessagePosition right) => left.CompareTo(right) > 0;

    public static bool operator <(MessagePosition left, MessagePosition right) => left.CompareTo(right) < 0;

    public static bool operator >=(MessagePosition left, MessagePosition right) => left.CompareTo(right) >= 0;

    public static bool operator <=(MessagePosition left, MessagePosition right) => left.CompareTo(right) <= 0;
}

/// <summary>Everything up to <see cref="Position"/> in a channel has been read by one account.</summary>
/// <param name="UserId">The account.</param>
/// <param name="ChannelId">
/// The channel; <see cref="Guid.Empty"/> for the account's floor, where every channel without a marker
/// of its own counts as read up to.
/// </param>
/// <param name="Position">How far.</param>
/// <param name="UpdatedAtUtc">When it last moved.</param>
public sealed record ReadMarkerRecord(Guid UserId, Guid ChannelId, MessagePosition Position, DateTime UpdatedAtUtc);

/// <summary>One account's mute on a channel or on the whole server.</summary>
/// <param name="UserId">The account.</param>
/// <param name="ScopeId">The channel; <see cref="NotificationScope.Server"/> for the whole server.</param>
/// <param name="MutedUntilUtc">When it ends; null for until it is turned off.</param>
/// <param name="UpdatedAtUtc">When it was set.</param>
public sealed record NotificationMuteRecord(Guid UserId, Guid ScopeId, DateTime? MutedUntilUtc, DateTime UpdatedAtUtc)
{
    /// <summary>Whether it is still in force at <paramref name="utcNow"/>.</summary>
    public bool IsActive(DateTime utcNow) => MutedUntilUtc is not { } until || until > utcNow;
}

/// <summary>The scope ids mutes use besides channel ids.</summary>
public static class NotificationScope
{
    /// <summary>The whole server: every channel in it, including ones created later.</summary>
    public static readonly Guid Server = Guid.Empty;
}

/// <summary>Which push service reaches a device.</summary>
public enum PushPlatform
{
    Apns = 1,
    Fcm = 2
}

/// <summary>Where to push to one device while it has no event stream open.</summary>
/// <param name="UserId">The device's account.</param>
/// <param name="DeviceId">The device.</param>
/// <param name="Platform">The push service the gateway forwards through.</param>
/// <param name="GatewayToken">What the push gateway handed the device; opaque here.</param>
/// <param name="PayloadKey">32 bytes: every push to the device is encrypted with it (AES-256-GCM).</param>
/// <param name="Tag">The device's own label for this server, echoed in every push.</param>
/// <param name="CreatedAtUtc">When it was registered.</param>
public sealed record PushTargetRecord(
    Guid UserId,
    Guid DeviceId,
    PushPlatform Platform,
    string GatewayToken,
    byte[] PayloadKey,
    string Tag,
    DateTime CreatedAtUtc);
