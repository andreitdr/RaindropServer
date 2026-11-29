namespace PushGateway;

/// <summary>Which push service delivers to a device. The byte values are sealed into gateway tokens; never renumber.</summary>
public enum PushPlatform : byte
{
    /// <summary>Apple Push Notification service (iOS).</summary>
    Apns = 1,

    /// <summary>Firebase Cloud Messaging HTTP v1 (Android).</summary>
    Fcm = 2
}

/// <summary>The wire names of <see cref="PushPlatform"/>.</summary>
public static class PushPlatforms
{
    /// <summary>Reads <c>"apns"</c> or <c>"fcm"</c>; anything else is refused.</summary>
    public static bool TryParse(string? value, out PushPlatform platform)
    {
        switch (value)
        {
            case "apns":
                platform = PushPlatform.Apns;
                return true;

            case "fcm":
                platform = PushPlatform.Fcm;
                return true;

            default:
                platform = default;
                return false;
        }
    }

    /// <summary>The wire name of <paramref name="platform"/>.</summary>
    public static string Name(PushPlatform platform) => platform == PushPlatform.Apns ? "apns" : "fcm";
}

/// <summary>
/// One device as the platform knows it: what a gateway token seals. Raindrop servers only ever hold
/// the sealed form, so they never see <see cref="Token"/>.
/// </summary>
/// <param name="Platform">The push service that delivers to it.</param>
/// <param name="AppId">The app's bundle id (APNs) or package name (FCM).</param>
/// <param name="Token">The device's raw APNs device token or FCM registration token.</param>
public sealed record DeviceTarget(PushPlatform Platform, string AppId, string Token)
{
    /// <summary>Never prints the token, so a record that reaches a log or an exception leaks nothing.</summary>
    public override string ToString() => $"{PushPlatforms.Name(Platform)} device of {AppId}";
}

/// <summary>What a push asks the device to do.</summary>
public enum PushKind
{
    /// <summary>A visible notification whose text the app's own extension fills in from the payload.</summary>
    Message,

    /// <summary>A silent push telling the app to withdraw notifications it already shows.</summary>
    Clear
}

/// <summary>One push, as the gateway forwards it.</summary>
/// <param name="Kind">Visible message or silent clear.</param>
/// <param name="Payload">
/// The Raindrop server's opaque payload, already encrypted to the device, as canonical base64. The
/// gateway never reads it.
/// </param>
/// <param name="CollapseId">
/// Groups notifications (APNs <c>thread-id</c> and <c>apns-collapse-id</c>; FCM data key), or null.
/// </param>
public sealed record PushNotification(PushKind Kind, string Payload, string? CollapseId)
{
    /// <summary>Never prints the payload.</summary>
    public override string ToString() => $"{Kind} push ({Payload.Length} base64 chars)";
}

/// <summary>What became of one push.</summary>
public enum PushOutcome
{
    /// <summary>The platform accepted it.</summary>
    Sent,

    /// <summary>The platform says the device token is gone or never was valid: drop it (HTTP 410).</summary>
    Unregistered,

    /// <summary>Anything else the platform or the network did wrong (HTTP 502). Retrying later may work.</summary>
    UpstreamFailed
}

/// <summary>One configured push service.</summary>
public interface IPushProvider
{
    /// <summary>The platform this provider delivers to.</summary>
    PushPlatform Platform { get; }

    /// <summary>Whether a registration for <paramref name="appId"/> can ever be delivered by this provider.</summary>
    bool Accepts(string appId);

    /// <summary>Sends one push. Never throws for an upstream failure; reports it instead.</summary>
    Task<PushOutcome> SendAsync(DeviceTarget target, PushNotification notification, CancellationToken cancellationToken);
}
