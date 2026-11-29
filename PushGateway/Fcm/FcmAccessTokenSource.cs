using System.Security.Cryptography;
using System.Text.Json;

namespace PushGateway.Fcm;

/// <summary>
/// OAuth2 for a service account (RFC 7523): a short RS256 assertion exchanged at Google's token
/// endpoint for an access token, which is cached until five minutes before it expires.
/// </summary>
public sealed class FcmAccessTokenSource : IDisposable
{
    /// <summary>The scope FCM HTTP v1 needs.</summary>
    public const string Scope = "https://www.googleapis.com/auth/firebase.messaging";

    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AssertionLifetime = TimeSpan.FromHours(1);

    private readonly FcmServiceAccount _account;
    private readonly IHttpClientFactory _clients;
    private readonly TimeProvider _time;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Cached? _cached;

    /// <summary>One token and when to stop using it, swapped as a whole so readers never see half of each.</summary>
    private sealed record Cached(string Token, DateTimeOffset RefreshAt);

    public FcmAccessTokenSource(FcmServiceAccount account, IHttpClientFactory clients, TimeProvider time)
    {
        _account = account;
        _clients = clients;
        _time = time;
    }

    /// <summary>A valid access token: the cached one, or a new one fetched once however many ask at once.</summary>
    /// <exception cref="HttpRequestException">Google refused the assertion or could not be reached.</exception>
    public async Task<string> GetAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _cached) is { } cached && _time.GetUtcNow() < cached.RefreshAt)
            return cached.Token;

        await _gate.WaitAsync(cancellationToken);

        try
        {
            var now = _time.GetUtcNow();

            if (Volatile.Read(ref _cached) is { } current && now < current.RefreshAt)
                return current.Token;

            using var response = await _clients.CreateClient(FcmSender.ClientName).PostAsync(
                _account.TokenUri,
                new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                    ["assertion"] = Assertion(now)
                }),
                cancellationToken);

            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"Google's token endpoint answered {(int)response.StatusCode}.", null, response.StatusCode);

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("access_token", out var token) ||
                token.ValueKind != JsonValueKind.String || token.GetString() is not { Length: > 0 } accessToken)
                throw new HttpRequestException("Google's token endpoint answered without an access token.");

            var lifetime = root.TryGetProperty("expires_in", out var expires) && expires.ValueKind == JsonValueKind.Number &&
                           expires.TryGetInt32(out var seconds) && seconds > 0
                ? TimeSpan.FromSeconds(seconds)
                : AssertionLifetime;

            var refreshAt = now + (lifetime > RefreshMargin * 2 ? lifetime - RefreshMargin : lifetime / 2);
            Volatile.Write(ref _cached, new Cached(accessToken, refreshAt));
            return accessToken;
        }
        catch (JsonException exception)
        {
            throw new HttpRequestException("Google's token endpoint answered something that is not JSON.", exception);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Forgets the cached token, after FCM said it is no longer good.</summary>
    public void Invalidate() => Volatile.Write(ref _cached, null);

    /// <summary>The signed JWT the token endpoint exchanges.</summary>
    internal string Assertion(DateTimeOffset now) =>
        Jwt.Sign(
            header =>
            {
                header.WriteString("alg", "RS256");
                header.WriteString("typ", "JWT");
            },
            claims =>
            {
                claims.WriteString("iss", _account.ClientEmail);
                claims.WriteString("scope", Scope);
                claims.WriteString("aud", _account.TokenUri.AbsoluteUri);
                claims.WriteNumber("iat", now.ToUnixTimeSeconds());
                claims.WriteNumber("exp", (now + AssertionLifetime).ToUnixTimeSeconds());
            },
            data => _account.PrivateKey.SignData(data, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();
}
