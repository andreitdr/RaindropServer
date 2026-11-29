using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace PushGateway.Fcm;

/// <summary>
/// Sends through FCM HTTP v1: a high-priority, data-only message (no <c>notification</c> block), so
/// the app's own handler wakes, decrypts <c>rd</c> and decides what to show.
/// </summary>
public sealed class FcmSender : IPushProvider, IDisposable
{
    /// <summary>The <see cref="IHttpClientFactory"/> name of the client FCM and OAuth requests go through.</summary>
    public const string ClientName = "fcm";

    /// <summary>FCM HTTP v1's origin.</summary>
    public const string Origin = "https://fcm.googleapis.com";

    private readonly IHttpClientFactory _clients;
    private readonly ILogger<FcmSender> _logger;
    private readonly FcmServiceAccount _account;
    private readonly FcmAccessTokenSource _tokens;
    private readonly Uri _sendUri;

    /// <exception cref="InvalidOperationException">The service-account file cannot be read, or names no project.</exception>
    public FcmSender(FcmOptions options, IHttpClientFactory clients, TimeProvider time, ILogger<FcmSender> logger)
    {
        _clients = clients;
        _logger = logger;
        _account = FcmServiceAccount.Parse(File.ReadAllText(GatewayOptions.ResolvePath(options.ServiceAccountPath)));

        var projectId = string.IsNullOrWhiteSpace(options.ProjectId) ? _account.ProjectId : options.ProjectId.Trim();

        if (!GatewayOptions.FirebaseProjectPattern().IsMatch(projectId))
        {
            _account.Dispose();
            throw new InvalidOperationException(
                "fcm.projectId: is not set and the service-account file names no project_id to fall back on.");
        }

        _tokens = new FcmAccessTokenSource(_account, clients, time);
        _sendUri = new Uri($"{Origin}/v1/projects/{projectId}/messages:send");
    }

    /// <inheritdoc />
    public PushPlatform Platform => PushPlatform.Fcm;

    /// <summary>The OAuth source, for tests that check the assertion's shape.</summary>
    internal FcmAccessTokenSource Tokens => _tokens;

    /// <summary>An FCM registration token is already bound to its app; any package name is accepted.</summary>
    public bool Accepts(string appId) => true;

    /// <inheritdoc />
    public async Task<PushOutcome> SendAsync(DeviceTarget target, PushNotification notification, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;

        try
        {
            var accessToken = await _tokens.GetAsync(cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Post, _sendUri)
            {
                Content = new ByteArrayContent(Body(target, notification))
            };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

            response = await _clients.CreateClient(ClientName).SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException exception)
        {
            _logger.LogWarning("FCM could not be reached or refused the service account ({Status}).",
                exception.StatusCode is { } status ? ((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture) : exception.HttpRequestError.ToString());
            return PushOutcome.UpstreamFailed;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("FCM did not answer in time.");
            return PushOutcome.UpstreamFailed;
        }

        using (response)
        {
            if (response.IsSuccessStatusCode)
                return PushOutcome.Sent;

            var error = await ReadErrorAsync(response, cancellationToken);

            if (error.TokenRejected)
                return PushOutcome.Unregistered;

            if (response.StatusCode == HttpStatusCode.Unauthorized)
                _tokens.Invalidate();

            _logger.LogWarning("FCM refused a push: {Status} {Reason}.", (int)response.StatusCode, error.Reason ?? "(no reason)");
            return PushOutcome.UpstreamFailed;
        }
    }

    /// <summary>
    /// The v1 message. Every data value must be a string; <c>collapse_id</c> is left out rather than
    /// sent empty when the server gave none.
    /// </summary>
    internal static byte[] Body(DeviceTarget target, PushNotification notification) =>
        Jwt.Json(body =>
        {
            body.WriteStartObject("message");
            body.WriteString("token", target.Token);
            body.WriteStartObject("data");
            body.WriteString("rd", notification.Payload);
            body.WriteString("kind", notification.Kind == PushKind.Message ? "message" : "clear");

            if (notification.CollapseId is { } collapseId)
                body.WriteString("collapse_id", collapseId);

            body.WriteEndObject();
            body.WriteStartObject("android");
            body.WriteString("priority", "HIGH");
            body.WriteEndObject();
            body.WriteEndObject();
        });

    /// <summary>What FCM's error says, and whether it is about the token itself.</summary>
    internal readonly record struct FcmError(bool TokenRejected, string? Reason);

    /// <summary>
    /// Reads a <c>google.rpc.Status</c> error. The token is rejected when the <c>FcmError</c> code is
    /// <c>UNREGISTERED</c>, or when it is <c>INVALID_ARGUMENT</c> and the violation is on
    /// <c>message.token</c> — an invalid argument anywhere else is this gateway's fault, not the device's.
    /// <c>SENDER_ID_MISMATCH</c> stays a 502 on purpose: it is what every token gets when the gateway
    /// holds the wrong project's credentials.
    /// </summary>
    internal static FcmError ParseError(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);

            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object)
                return new FcmError(false, null);

            var status = Text(error, "status");
            var message = Text(error, "message");
            string? errorCode = null;
            var onToken = false;

            if (error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
                foreach (var detail in details.EnumerateArray())
                {
                    if (detail.ValueKind != JsonValueKind.Object)
                        continue;

                    var type = Text(detail, "@type") ?? "";

                    if (type.EndsWith("google.firebase.fcm.v1.FcmError", StringComparison.Ordinal))
                        errorCode ??= Text(detail, "errorCode");
                    else if (type.EndsWith("google.rpc.BadRequest", StringComparison.Ordinal) &&
                             detail.TryGetProperty("fieldViolations", out var violations) &&
                             violations.ValueKind == JsonValueKind.Array)
                        onToken |= violations.EnumerateArray().Any(violation =>
                            violation.ValueKind == JsonValueKind.Object && Text(violation, "field") == "message.token");
                }

            // Not every invalid-token answer carries the BadRequest detail; its message always names the token.
            onToken |= message?.Contains("registration token", StringComparison.OrdinalIgnoreCase) == true;

            var code = errorCode ?? status;
            var rejected = code == "UNREGISTERED" || (code == "INVALID_ARGUMENT" && onToken);

            return new FcmError(rejected, code is { Length: <= 64 } && code.All(c => char.IsAsciiLetterUpper(c) || c == '_') ? code : null);
        }
        catch (JsonException)
        {
            return new FcmError(false, null);
        }
    }

    private static async Task<FcmError> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        return ParseError(body);
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <inheritdoc />
    public void Dispose()
    {
        _tokens.Dispose();
        _account.Dispose();
    }
}
