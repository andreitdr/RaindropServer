using System.Security.Cryptography;

namespace PushGateway.Apns;

/// <summary>
/// The provider token APNs authenticates every request with: an ES256 JWT naming the key id and the
/// team, signed with the .p8 key, and reused for <see cref="Lifetime"/>.
/// </summary>
/// <remarks>
/// Apple refuses a token older than an hour (<c>ExpiredProviderToken</c>) and one replaced more often
/// than every 20 minutes (<c>TooManyProviderTokenUpdates</c>), so one is cached for 50 minutes and a
/// forced refresh is honoured only once the current one is at least 20 minutes old.
/// </remarks>
public sealed class ApnsJwtSigner : IDisposable
{
    /// <summary>How long one token is reused.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(50);

    /// <summary>The youngest token Apple lets a provider replace.</summary>
    public static readonly TimeSpan MinimumRefreshAge = TimeSpan.FromMinutes(20);

    private readonly ECDsa _key;
    private readonly string _keyId;
    private readonly string _teamId;
    private readonly TimeProvider _time;
    private readonly Lock _gate = new();
    private string? _current;
    private DateTimeOffset _issuedAt;

    /// <param name="pem">The .p8 file's contents: a PKCS#8 P-256 private key.</param>
    /// <exception cref="InvalidOperationException">The key is not a P-256 private key.</exception>
    public ApnsJwtSigner(string pem, string keyId, string teamId, TimeProvider time)
    {
        _key = ECDsa.Create();

        try
        {
            _key.ImportFromPem(pem);
        }
        catch (ArgumentException exception)
        {
            _key.Dispose();
            throw new InvalidOperationException("apns.keyPath: is not a PEM private key (an AuthKey_*.p8 file).", exception);
        }

        if (_key.KeySize != 256)
        {
            _key.Dispose();
            throw new InvalidOperationException("apns.keyPath: is not a P-256 key; APNs keys always are.");
        }

        _keyId = keyId;
        _teamId = teamId;
        _time = time;
    }

    /// <summary>The token to send now: the cached one, or a new one when it has aged out.</summary>
    public string Current()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();

            if (_current is null || now - _issuedAt >= Lifetime || now < _issuedAt)
            {
                _current = Create(now);
                _issuedAt = now;
            }

            return _current;
        }
    }

    /// <summary>
    /// Drops the cached token after Apple called it expired, unless it is younger than Apple lets a
    /// provider replace — then the next request reuses it rather than earning
    /// <c>TooManyProviderTokenUpdates</c>.
    /// </summary>
    public void Invalidate()
    {
        lock (_gate)
            if (_time.GetUtcNow() - _issuedAt >= MinimumRefreshAge)
                _current = null;
    }

    private string Create(DateTimeOffset now) =>
        Jwt.Sign(
            header =>
            {
                header.WriteString("alg", "ES256");
                header.WriteString("kid", _keyId);
            },
            claims =>
            {
                claims.WriteString("iss", _teamId);
                claims.WriteNumber("iat", now.ToUnixTimeSeconds());
            },
            data => _key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

    /// <inheritdoc />
    public void Dispose() => _key.Dispose();
}
