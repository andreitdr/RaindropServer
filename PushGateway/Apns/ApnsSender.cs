using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace PushGateway.Apns;

/// <summary>
/// Sends to Apple's push service over HTTP/2 with token-based authentication.
/// </summary>
/// <remarks>
/// A <see cref="PushKind.Message"/> is a visible alert with placeholder text and
/// <c>mutable-content: 1</c>, so the app's Notification Service Extension wakes, decrypts
/// <c>rd</c> and replaces the text before anything shows. A <see cref="PushKind.Clear"/> is a
/// background push (<c>content-available: 1</c>), which iOS delivers at low priority.
/// </remarks>
public sealed class ApnsSender : IPushProvider, IDisposable
{
    /// <summary>The <see cref="IHttpClientFactory"/> name of the client APNs requests go through.</summary>
    public const string ClientName = "apns";

    /// <summary>Apple's production endpoint.</summary>
    public const string ProductionOrigin = "https://api.push.apple.com";

    /// <summary>Apple's development endpoint, for apps signed for development.</summary>
    public const string SandboxOrigin = "https://api.sandbox.push.apple.com";

    /// <summary>What a message shows if the extension cannot replace it. Never message text.</summary>
    public const string PlaceholderAlert = "New message";

    private readonly IHttpClientFactory _clients;
    private readonly ILogger<ApnsSender> _logger;
    private readonly ApnsJwtSigner _signer;
    private readonly string _origin;
    private readonly string _bundleId;

    /// <exception cref="InvalidOperationException">The .p8 key cannot be read.</exception>
    public ApnsSender(ApnsOptions options, IHttpClientFactory clients, TimeProvider time, ILogger<ApnsSender> logger)
    {
        _clients = clients;
        _logger = logger;
        _bundleId = options.BundleId.Trim();
        _origin = options.Sandbox ? SandboxOrigin : ProductionOrigin;
        _signer = new ApnsJwtSigner(
            File.ReadAllText(GatewayOptions.ResolvePath(options.KeyPath)),
            options.KeyId.Trim(),
            options.TeamId.Trim(),
            time);
    }

    /// <inheritdoc />
    public PushPlatform Platform => PushPlatform.Apns;

    /// <summary>The signer, for tests that check the token's shape.</summary>
    internal ApnsJwtSigner Signer => _signer;

    /// <summary>APNs routes by topic, and a token is only good for the bundle id it was issued to.</summary>
    public bool Accepts(string appId) => string.Equals(appId, _bundleId, StringComparison.Ordinal);

    /// <inheritdoc />
    public async Task<PushOutcome> SendAsync(DeviceTarget target, PushNotification notification, CancellationToken cancellationToken)
    {
        using var request = BuildRequest(target, notification);
        HttpResponseMessage response;

        try
        {
            response = await _clients.CreateClient(ClientName).SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException exception)
        {
            // Only the error category: the exception's text can name the request URI, which holds the token.
            _logger.LogWarning("APNs could not be reached ({Error}).", exception.HttpRequestError);
            return PushOutcome.UpstreamFailed;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("APNs did not answer in time.");
            return PushOutcome.UpstreamFailed;
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
                return PushOutcome.Sent;

            var reason = await ReadReasonAsync(response, cancellationToken);

            // 410 is Apple's "this token is no longer active for the topic" (Unregistered, ExpiredToken);
            // BadDeviceToken arrives as 400. DeviceTokenNotForTopic is deliberately not here: it is what
            // every token gets when apns.bundleId is wrong, and answering 410 for it would make every
            // Raindrop server forget every iPhone over one typo.
            if (response.StatusCode == HttpStatusCode.Gone || reason is "BadDeviceToken" or "Unregistered" or "ExpiredToken")
                return PushOutcome.Unregistered;

            if (reason == "ExpiredProviderToken")
                _signer.Invalidate();

            _logger.LogWarning("APNs refused a push: {Status} {Reason}.", (int)response.StatusCode, reason ?? "(no reason)");
            return PushOutcome.UpstreamFailed;
        }
    }

    private HttpRequestMessage BuildRequest(DeviceTarget target, PushNotification notification)
    {
        var message = notification.Kind == PushKind.Message;
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"{_origin}/3/device/{target.Token}"))
        {
            Version = HttpVersion.Version20,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new ByteArrayContent(Body(notification))
        };

        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue("bearer", _signer.Current());
        request.Headers.TryAddWithoutValidation("apns-topic", _bundleId);
        request.Headers.TryAddWithoutValidation("apns-push-type", message ? "alert" : "background");
        // Apple requires priority 5 for background pushes and drops them otherwise.
        request.Headers.TryAddWithoutValidation("apns-priority", message ? "10" : "5");

        if (message && notification.CollapseId is { } collapseId)
            request.Headers.TryAddWithoutValidation("apns-collapse-id", collapseId);

        return request;
    }

    /// <summary>The JSON body: <c>aps</c> for iOS, then the opaque payload under <c>rd</c>.</summary>
    internal static byte[] Body(PushNotification notification) =>
        Jwt.Json(body =>
        {
            body.WriteStartObject("aps");

            if (notification.Kind == PushKind.Message)
            {
                body.WriteStartObject("alert");
                body.WriteString("body", PlaceholderAlert);
                body.WriteEndObject();
                body.WriteNumber("mutable-content", 1);

                if (notification.CollapseId is { } collapseId)
                    body.WriteString("thread-id", collapseId);
            }
            else
            {
                body.WriteNumber("content-available", 1);
            }

            body.WriteEndObject();
            body.WriteString("rd", notification.Payload);
            body.WriteString("kind", notification.Kind == PushKind.Message ? "message" : "clear");
        });

    /// <summary>APNs' error body is <c>{"reason": "..."}</c>; only a short, word-like reason is kept for the log.</summary>
    private static async Task<string?> ReadReasonAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);

            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("reason", out var reason) &&
                reason.ValueKind == JsonValueKind.String &&
                reason.GetString() is { Length: > 0 and <= 64 } text &&
                text.All(char.IsAsciiLetterOrDigit))
                return text;
        }
        catch (JsonException)
        {
        }

        return null;
    }

    /// <inheritdoc />
    public void Dispose() => _signer.Dispose();
}
