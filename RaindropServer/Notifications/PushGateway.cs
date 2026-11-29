using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;

namespace RaindropServer.Notifications;

/// <summary>What a push is for.</summary>
public enum PushKind
{
    /// <summary>A message arrived: show it.</summary>
    Message,

    /// <summary>A channel was read on another device: take down what is shown for it.</summary>
    Clear
}

/// <summary>How the gateway answered.</summary>
public enum PushResult
{
    /// <summary>Handed to Apple or Google.</summary>
    Delivered,

    /// <summary>The device's token is no longer valid: forget the target.</summary>
    Gone,

    /// <summary>Not delivered this time; worth trying again.</summary>
    Failed
}

/// <summary>
/// Where pushes are sent. The default posts them to the push gateway named by
/// <see cref="NotificationOptions.PushGatewayUrl"/>; a test or a plugin replaces it.
/// </summary>
public interface IPushGateway
{
    /// <summary>Sends one encrypted push. Never throws for a delivery failure: it answers one.</summary>
    Task<PushResult> SendAsync(
        PushTargetRecord target, byte[] payload, string collapseId, PushKind kind, CancellationToken cancellationToken);
}

/// <summary>
/// The push gateway's HTTP API: <c>POST {gateway}/v1/push</c> with the target's gateway token, the
/// encrypted payload, a collapse id and the kind. 2xx is delivered, 410 is a token that is gone, and
/// anything else — another status, a timeout, no network — is a failure worth retrying.
/// </summary>
public sealed class HttpPushGateway : IPushGateway, IDisposable
{
    private readonly HttpClient _http;
    private readonly NotificationOptions _options;

    public HttpPushGateway(NotificationOptions options)
    {
        _options = options;
        _http = new HttpClient { Timeout = options.PushTimeout };
    }

    /// <inheritdoc />
    public async Task<PushResult> SendAsync(
        PushTargetRecord target, byte[] payload, string collapseId, PushKind kind, CancellationToken cancellationToken)
    {
        if (_options.PushGatewayUrl is not { } gateway)
            return PushResult.Failed;

        var body = new PushRequest(
            target.GatewayToken,
            Convert.ToBase64String(payload),
            collapseId,
            kind == PushKind.Message ? "message" : "clear");

        try
        {
            using var response = await _http.PostAsJsonAsync(new Uri(gateway, "v1/push"), body, cancellationToken);

            if (response.IsSuccessStatusCode)
                return PushResult.Delivered;

            return response.StatusCode == HttpStatusCode.Gone ? PushResult.Gone : PushResult.Failed;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return PushResult.Failed;
        }
    }

    public void Dispose() => _http.Dispose();

    private sealed record PushRequest(
        [property: JsonPropertyName("gateway_token")] string GatewayToken,
        [property: JsonPropertyName("payload")] string Payload,
        [property: JsonPropertyName("collapse_id")] string CollapseId,
        [property: JsonPropertyName("kind")] string Kind);
}
