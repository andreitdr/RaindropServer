using System.Net.Http.Json;
using System.Text.Json;
using RaindropServer.Configuration;

namespace RaindropServer.Notifications;

/// <summary>
/// Asks the push gateway, from where this server runs, whether it is there and can push anywhere —
/// found out at startup (and by <c>ServerCli check</c>) rather than from the first phone that never
/// hears about a message.
/// </summary>
/// <remarks>
/// A gateway that cannot be reached is a warning, not an error: it may only be down for a moment, and
/// everything else about notifications works without it. An address that answers but is not a push
/// gateway, or a gateway that has credentials for neither Apple nor Google, is a configuration
/// mistake that will not fix itself, and is an error.
/// </remarks>
public sealed class PushGatewayStartupCheck : IStartupCheck
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly NotificationOptions _options;
    private readonly Func<HttpClient> _http;

    public PushGatewayStartupCheck(NotificationOptions options) : this(options, () => new HttpClient()) { }

    /// <summary>For tests: where the check's requests go.</summary>
    public PushGatewayStartupCheck(NotificationOptions options, Func<HttpClient> http)
    {
        _options = options;
        _http = http;
    }

    public string Name => "notifications (push gateway)";

    public async Task CheckAsync(ConfigurationReport report, CancellationToken cancellationToken)
    {
        if (!_options.Enabled)
            return;

        var section = report.Section("notifications");

        if (_options.PushGatewayUrl is not { } gateway)
        {
            section.Warn("pushGatewayUrl",
                "is empty, so phones are told about messages only while the Raindrop app is running.",
                "Give your own push gateway's https address to push to phones that are closed (docs/push-gateway.md).");
            return;
        }

        var health = new Uri(gateway, "v1/health");
        using var http = _http();
        http.Timeout = Timeout;

        HttpResponseMessage response;
        try
        {
            response = await http.GetAsync(health, cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            section.Warn("pushGatewayUrl",
                $"is {gateway}, which this server could not reach ({Describe(ex)}). Phones get no pushes until it can.",
                "Check the domain's DNS record, the reverse proxy in front of the gateway, and that the gateway is running.");
            return;
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                section.Error("pushGatewayUrl",
                    $"is {gateway}, which answered {(int)response.StatusCode} instead of a push gateway's health.",
                    "Point it at a Raindrop push gateway (its /v1/health answers which providers it has).");
                return;
            }

            GatewayHealth? providers;
            try
            {
                providers = await response.Content.ReadFromJsonAsync<GatewayHealth>(cancellationToken);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                providers = null;
            }

            if (providers is null)
            {
                section.Error("pushGatewayUrl",
                    $"is {gateway}, which answers, but not as a Raindrop push gateway.",
                    "Point it at a Raindrop push gateway (its /v1/health answers which providers it has).");
                return;
            }

            if (!providers.Apns && !providers.Fcm)
                section.Error("pushGatewayUrl",
                    $"is {gateway}, a push gateway with no Apple or Google credentials, so it can push to nobody.",
                    "Give the gateway an APNs key and/or a Firebase service account (push-setup.sh).");
            else if (!providers.Apns)
                section.Warn("pushGatewayUrl",
                    $"is {gateway}, which pushes to Android only: it has no APNs key, so iPhones are not pushed to.");
            else if (!providers.Fcm)
                section.Warn("pushGatewayUrl",
                    $"is {gateway}, which pushes to iPhones only: it has no Firebase service account, so Android phones are not pushed to.");
        }
    }

    private static string Describe(Exception ex) => ex switch
    {
        TaskCanceledException => $"no answer within {Timeout.TotalSeconds:0} seconds",
        HttpRequestException { InnerException: { } inner } => inner.Message,
        _ => ex.Message
    };

    private sealed record GatewayHealth(
        [property: System.Text.Json.Serialization.JsonPropertyName("apns")] bool Apns,
        [property: System.Text.Json.Serialization.JsonPropertyName("fcm")] bool Fcm);
}
