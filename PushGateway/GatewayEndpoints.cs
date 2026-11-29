using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PushGateway.Tokens;

namespace PushGateway;

/// <summary>Body of <c>POST /v1/register</c>.</summary>
public sealed record RegisterRequest(
    [property: JsonPropertyName("platform")] string? Platform,
    [property: JsonPropertyName("platform_token")] string? PlatformToken,
    [property: JsonPropertyName("app_id")] string? AppId);

/// <summary>Answer of <c>POST /v1/register</c>.</summary>
public sealed record RegisterResponse([property: JsonPropertyName("gateway_token")] string GatewayToken);

/// <summary>Body of <c>POST /v1/push</c>.</summary>
public sealed record PushRequest(
    [property: JsonPropertyName("gateway_token")] string? GatewayToken,
    [property: JsonPropertyName("payload")] string? Payload,
    [property: JsonPropertyName("collapse_id")] string? CollapseId,
    [property: JsonPropertyName("kind")] string? Kind);

/// <summary>
/// The gateway's HTTP surface. Every refusal is <c>{"error": "&lt;code&gt;"}</c>; the codes are listed in
/// <c>docs/push-gateway.md</c>. Nothing here logs a token or a payload.
/// </summary>
public static class GatewayEndpoints
{
    /// <summary>The largest request body read, in bytes. A push is under 3 KiB of JSON.</summary>
    public const int MaximumBodyBytes = 16 * 1024;

    /// <summary>The largest payload forwarded, in decoded bytes.</summary>
    public const int MaximumPayloadBytes = 2048;

    /// <summary>The longest collapse id, in bytes: APNs' limit for <c>apns-collapse-id</c>.</summary>
    public const int MaximumCollapseIdBytes = 64;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Maps <c>/v1/register</c>, <c>/v1/push</c> and <c>/v1/health</c>.</summary>
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/register", RegisterAsync).RequireRateLimiting(GatewayRateLimits.RegisterPolicy);
        app.MapPost("/v1/push", PushAsync).RequireRateLimiting(GatewayRateLimits.PushPolicy);
        app.MapGet("/v1/health", (IEnumerable<IPushProvider> providers) =>
        {
            var configured = providers.Select(provider => provider.Platform).ToHashSet();
            return Results.Json(new Dictionary<string, bool>
            {
                ["apns"] = configured.Contains(PushPlatform.Apns),
                ["fcm"] = configured.Contains(PushPlatform.Fcm)
            });
        });
    }

    private static async Task<IResult> RegisterAsync(
        HttpContext http, GatewayTokenSealer sealer, IEnumerable<IPushProvider> providers)
    {
        var (request, refusal) = await ReadAsync<RegisterRequest>(http);

        if (request is null)
            return refusal!;

        if (!PushPlatforms.TryParse(request.Platform, out var platform))
            return Error(StatusCodes.Status400BadRequest, "invalid_platform");

        if (request.AppId is not { Length: > 0 and <= GatewayTokenSealer.MaximumAppIdBytes } appId ||
            !GatewayOptions.AppIdPattern().IsMatch(appId))
            return Error(StatusCodes.Status400BadRequest, "invalid_app_id");

        if (NormalizeToken(platform, request.PlatformToken) is not { } token)
            return Error(StatusCodes.Status400BadRequest, "invalid_platform_token");

        if (providers.FirstOrDefault(provider => provider.Platform == platform) is not { } chosen)
            return Error(StatusCodes.Status503ServiceUnavailable, "provider_unavailable");

        if (!chosen.Accepts(appId))
            return Error(StatusCodes.Status400BadRequest, "unknown_app");

        return Results.Json(new RegisterResponse(sealer.Seal(new DeviceTarget(platform, appId, token))), Json);
    }

    private static async Task<IResult> PushAsync(
        HttpContext http, GatewayTokenSealer sealer, IEnumerable<IPushProvider> providers, GatewayRateLimits limits)
    {
        var (request, refusal) = await ReadAsync<PushRequest>(http);

        if (request is null)
            return refusal!;

        if (!sealer.TryOpen(request.GatewayToken, out var target))
            return Error(StatusCodes.Status400BadRequest, "invalid_gateway_token");

        PushKind kind;

        switch (request.Kind)
        {
            case "message":
                kind = PushKind.Message;
                break;
            case "clear":
                kind = PushKind.Clear;
                break;
            default:
                return Error(StatusCodes.Status400BadRequest, "invalid_kind");
        }

        var payload = request.Payload;

        // Length first, so an enormous string is never scanned: 2048 bytes are at most 2732 base64 chars.
        if (payload is { Length: > (MaximumPayloadBytes + 2) / 3 * 4 })
            return Error(StatusCodes.Status413PayloadTooLarge, "payload_too_large");

        if (string.IsNullOrEmpty(payload) || !Base64.IsValid(payload, out var decodedLength) || decodedLength == 0)
            return Error(StatusCodes.Status400BadRequest, "invalid_payload");

        if (decodedLength > MaximumPayloadBytes)
            return Error(StatusCodes.Status413PayloadTooLarge, "payload_too_large");

        var collapseId = string.IsNullOrEmpty(request.CollapseId) ? null : request.CollapseId;

        if (collapseId is not null &&
            (collapseId.Length > MaximumCollapseIdBytes || !collapseId.All(c => c is > ' ' and < '\u007f')))
            return Error(StatusCodes.Status400BadRequest, "invalid_collapse_id");

        if (providers.FirstOrDefault(provider => provider.Platform == target.Platform) is not { } provider)
            return Error(StatusCodes.Status503ServiceUnavailable, "provider_unavailable");

        if (!limits.TryAcquireDevice(target, out var retryAfter))
        {
            GatewayRateLimits.SetRetryAfter(http.Response, retryAfter);
            return Error(StatusCodes.Status429TooManyRequests, "rate_limited");
        }

        // Re-encoded so what goes upstream is canonical base64 whatever whitespace the caller sent.
        var canonical = Convert.ToBase64String(Convert.FromBase64String(payload));
        var outcome = await provider.SendAsync(target, new PushNotification(kind, canonical, collapseId), http.RequestAborted);

        return outcome switch
        {
            PushOutcome.Sent => Results.Json(new Dictionary<string, string> { ["status"] = "sent" }),
            PushOutcome.Unregistered => Error(StatusCodes.Status410Gone, "unregistered"),
            _ => Error(StatusCodes.Status502BadGateway, "upstream_failed")
        };
    }

    /// <summary>
    /// The platform token in the form the platform wants, or null when it cannot be one: APNs device
    /// tokens are hex (sent lower-case), FCM registration tokens are URL-safe text.
    /// </summary>
    internal static string? NormalizeToken(PushPlatform platform, string? token)
    {
        if (string.IsNullOrEmpty(token))
            return null;

        return platform switch
        {
            PushPlatform.Apns when token.Length is >= 32 and <= 400 && token.Length % 2 == 0 && token.All(char.IsAsciiHexDigit)
                => token.ToLowerInvariant(),
            PushPlatform.Fcm when token.Length is >= 16 and <= 4096 &&
                                  token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':' or '.')
                => token,
            _ => null
        };
    }

    /// <summary>A refusal in the gateway's one error shape.</summary>
    internal static IResult Error(int status, string code) =>
        Results.Json(new Dictionary<string, string> { ["error"] = code }, statusCode: status);

    /// <summary>
    /// Reads a JSON body of at most <see cref="MaximumBodyBytes"/>, enforced here as well as by Kestrel
    /// so the limit holds behind any server.
    /// </summary>
    private static async Task<(T? Value, IResult? Refusal)> ReadAsync<T>(HttpContext http) where T : class
    {
        var request = http.Request;

        if (!request.HasJsonContentType())
            return (null, Error(StatusCodes.Status415UnsupportedMediaType, "unsupported_media_type"));

        if (request.ContentLength > MaximumBodyBytes)
            return (null, Error(StatusCodes.Status413PayloadTooLarge, "request_too_large"));

        var buffer = new byte[MaximumBodyBytes + 1];
        var read = 0;

        try
        {
            int chunk;

            while (read < buffer.Length &&
                   (chunk = await request.Body.ReadAsync(buffer.AsMemory(read), http.RequestAborted)) > 0)
                read += chunk;
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (null, Error(StatusCodes.Status413PayloadTooLarge, "request_too_large"));
        }

        if (read > MaximumBodyBytes)
            return (null, Error(StatusCodes.Status413PayloadTooLarge, "request_too_large"));

        try
        {
            return JsonSerializer.Deserialize<T>(buffer.AsSpan(0, read), Json) is { } value
                ? (value, null)
                : (null, Error(StatusCodes.Status400BadRequest, "invalid_request"));
        }
        catch (JsonException)
        {
            return (null, Error(StatusCodes.Status400BadRequest, "invalid_request"));
        }
    }
}
