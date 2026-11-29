using RaindropServer.Configuration;

namespace RaindropServer.Notifications;

/// <summary>Server-owner settings for notifications: where phone pushes go.</summary>
public sealed class NotificationOptions
{
    /// <summary>
    /// The push gateway this server sends phone pushes through, e.g. <c>https://push.example.org</c>.
    /// Null: this server does not push, and phones only hear about messages while their app is running.
    /// Clients are told it in the handshake, and register only with a gateway their app trusts.
    /// </summary>
    public Uri? PushGatewayUrl { get; set; }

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
