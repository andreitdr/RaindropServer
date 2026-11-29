using RaindropServer.Configuration;

namespace RaindropServer.Notifications;

/// <summary>
/// Server-owner settings for notifications: whether this server keeps them at all, and where phone
/// pushes go. Off unless the owner turns it on: it is the owner's choice whether members' read state
/// and mutes are kept here, and whether pushes leave the server for a gateway.
/// </summary>
public sealed class NotificationOptions
{
    /// <summary>
    /// Whether this server keeps read markers and mutes, lets clients notify for its messages, and
    /// pushes to phones. Off by default. Off, it does not advertise <c>notifications.v1</c>, refuses
    /// <c>NotificationService</c> with <c>notifications_disabled</c>, stores nothing and pushes nothing;
    /// clients show no unread dots and offer no mute.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The push gateway this server sends phone pushes through, e.g. <c>https://push.example.org</c>:
    /// the owner's own, which holds the credentials of the app its members use. Null: this server does
    /// not push, and phones only hear about messages while their app is running. Only used while
    /// <see cref="Enabled"/>. Clients are told it in the handshake and register with it.
    /// </summary>
    public Uri? PushGatewayUrl { get; set; }

    /// <summary>The gateway pushes go through: <see cref="PushGatewayUrl"/>, while notifications are on.</summary>
    public Uri? ActiveGateway => Enabled ? PushGatewayUrl : null;

    /// <summary>How long one call to the gateway may take before it counts as failed.</summary>
    public TimeSpan PushTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How many pushes may wait to be sent. A server this far behind drops new ones, because a push
    /// arriving minutes late is worth less than the delay everything else would suffer.
    /// </summary>
    public int MaximumPendingPushes { get; set; } = 1000;

    /// <summary>How many times a push the gateway could not take is tried in all.</summary>
    public int PushAttempts { get; set; } = 3;

    /// <summary>Reports what cannot work, under the <c>notifications</c> section.</summary>
    public void Validate(ConfigurationReport report)
    {
        if (!Enabled && PushGatewayUrl is not null)
            report.Warn("pushGatewayUrl", "is set, but notifications are off (enabled is false), so nothing is pushed.",
                "Set enabled to true to use it, or leave pushGatewayUrl empty.");

        if (PushGatewayUrl is { } url)
        {
            if (!url.IsAbsoluteUri || (url.Scheme != Uri.UriSchemeHttps && !url.IsLoopback))
                report.Error("pushGatewayUrl", $"is '{url}', which is not an https address.",
                    "Pushes carry nothing readable, but the gateway token is still worth keeping off the open network.");
        }

        report.Range("pushTimeout", PushTimeout, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1));
        report.Range("maximumPendingPushes", MaximumPendingPushes, 1, 1_000_000);
        report.Range("pushAttempts", PushAttempts, 1, 10);
    }
}
