using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PushGateway.Apns;
using PushGateway.Fcm;
using PushGateway.Tokens;

namespace PushGateway.Tests;

/// <summary>Gateway-token sealing, and the two JWTs the providers authenticate with.</summary>
public sealed class TokenAndSigningTests
{
    private static readonly DeviceTarget Apns = new(PushPlatform.Apns, "com.example.raindrop", new string('a', 64));
    private static readonly DeviceTarget Fcm = new(PushPlatform.Fcm, "com.example.raindrop.android", "fcm1:" + new string('x', 150));

    private static GatewayTokenSealer NewSealer() => new(RandomNumberGenerator.GetBytes(32));

    [Fact]
    public void Sealed_tokens_open_to_the_same_device()
    {
        var sealer = NewSealer();

        foreach (var target in new[] { Apns, Fcm, Apns with { AppId = "é.unicode-app" } })
        {
            var token = sealer.Seal(target);

            Assert.True(sealer.TryOpen(token, out var opened));
            Assert.Equal(target, opened);
            Assert.DoesNotContain(target.Token, token, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain('=', token); // base64url, unpadded
            Assert.DoesNotContain('+', token);
            Assert.DoesNotContain('/', token);
        }
    }

    [Fact]
    public void Sealing_twice_gives_different_tokens_for_one_device()
    {
        var sealer = NewSealer();
        var first = sealer.Seal(Apns);
        var second = sealer.Seal(Apns);

        Assert.NotEqual(first, second);
        Assert.True(sealer.TryOpen(second, out var opened));
        Assert.Equal(Apns, opened);
    }

    [Fact]
    public void Every_altered_byte_is_refused()
    {
        var sealer = NewSealer();
        var bytes = Base64Url.DecodeFromChars(sealer.Seal(Fcm));

        for (var index = 0; index < bytes.Length; index++)
        {
            var altered = (byte[])bytes.Clone();
            altered[index] ^= 0x01;

            Assert.False(sealer.TryOpen(Base64Url.EncodeToString(altered), out _), $"byte {index} was not authenticated");
        }
    }

    [Fact]
    public void Truncated_extended_foreign_and_garbage_tokens_are_refused()
    {
        var sealer = NewSealer();
        var token = sealer.Seal(Apns);
        var bytes = Base64Url.DecodeFromChars(token);

        Assert.False(sealer.TryOpen(Base64Url.EncodeToString(bytes.AsSpan(0, bytes.Length - 1)), out _));
        Assert.False(sealer.TryOpen(Base64Url.EncodeToString([.. bytes, 0]), out _));
        Assert.False(sealer.TryOpen(Base64Url.EncodeToString(bytes.AsSpan(0, 20)), out _));
        Assert.False(NewSealer().TryOpen(token, out _)); // another gateway's secret
        Assert.False(sealer.TryOpen("not base64url!", out _));
        Assert.False(sealer.TryOpen("", out _));
        Assert.False(sealer.TryOpen(null, out _));
        Assert.False(sealer.TryOpen(new string('A', GatewayTokenSealer.MaximumTokenChars + 1), out _));
    }

    [Fact]
    public void A_token_claiming_another_format_version_is_refused()
    {
        var sealer = NewSealer();
        var bytes = Base64Url.DecodeFromChars(sealer.Seal(Apns));
        bytes[0] = 2;

        Assert.False(sealer.TryOpen(Base64Url.EncodeToString(bytes), out _));
    }

    [Fact]
    public void The_secret_must_be_32_bytes()
    {
        Assert.Throws<ArgumentException>(() => new GatewayTokenSealer(new byte[16]));
        Assert.Throws<ArgumentException>(() => new GatewayTokenSealer(new byte[33]));
    }

    [Fact]
    public void Device_targets_never_print_their_token()
    {
        Assert.DoesNotContain(Apns.Token, Apns.ToString());
        Assert.DoesNotContain("payload-bytes", new PushNotification(PushKind.Message, "payload-bytes", null).ToString());
    }

    // ── APNs provider token ──────────────────────────────────────────────────

    [Fact]
    public void Apns_jwt_is_es256_with_kid_iss_and_iat_and_verifies_with_the_key()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var clock = new ManualClock();
        using var signer = new ApnsJwtSigner(key.ExportPkcs8PrivateKeyPem(), "ABC123DEFG", "TEAM123456", clock);

        var jwt = signer.Current();
        var (header, claims, signingInput, signature) = Split(jwt);

        Assert.Equal("ES256", header.GetProperty("alg").GetString());
        Assert.Equal("ABC123DEFG", header.GetProperty("kid").GetString());
        Assert.Equal(2, header.EnumerateObject().Count());
        Assert.Equal("TEAM123456", claims.GetProperty("iss").GetString());
        Assert.Equal(clock.Now.ToUnixTimeSeconds(), claims.GetProperty("iat").GetInt64());
        Assert.Equal(2, claims.EnumerateObject().Count());
        Assert.Equal(64, signature.Length); // r ‖ s, not DER
        Assert.True(key.VerifyData(signingInput, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    [Fact]
    public void Apns_jwt_is_reused_for_fifty_minutes_then_replaced()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var clock = new ManualClock();
        using var signer = new ApnsJwtSigner(key.ExportPkcs8PrivateKeyPem(), "ABC123DEFG", "TEAM123456", clock);

        var first = signer.Current();
        clock.Now += TimeSpan.FromMinutes(49);
        Assert.Same(first, signer.Current());

        clock.Now += TimeSpan.FromMinutes(1);
        var second = signer.Current();
        Assert.NotEqual(first, second);
        Assert.Equal(clock.Now.ToUnixTimeSeconds(), Split(second).Claims.GetProperty("iat").GetInt64());
    }

    [Fact]
    public void Apns_jwt_refresh_is_not_forced_sooner_than_twenty_minutes()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var clock = new ManualClock();
        using var signer = new ApnsJwtSigner(key.ExportPkcs8PrivateKeyPem(), "ABC123DEFG", "TEAM123456", clock);

        var first = signer.Current();
        clock.Now += TimeSpan.FromMinutes(5);
        signer.Invalidate();
        Assert.Same(first, signer.Current());

        clock.Now += TimeSpan.FromMinutes(20);
        signer.Invalidate();
        Assert.NotEqual(first, signer.Current());
    }

    [Fact]
    public void Apns_key_must_be_a_p256_private_key()
    {
        using var rsa = RSA.Create(2048);
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);

        Assert.Throws<InvalidOperationException>(() => new ApnsJwtSigner("not a key", "A", "B", TimeProvider.System));
        Assert.Throws<InvalidOperationException>(() => new ApnsJwtSigner(p384.ExportPkcs8PrivateKeyPem(), "A", "B", TimeProvider.System));
    }

    // ── FCM OAuth assertion ──────────────────────────────────────────────────

    [Fact]
    public void Fcm_service_account_files_are_checked()
    {
        Assert.Throws<InvalidOperationException>(() => FcmServiceAccount.Parse("{"));
        Assert.Throws<InvalidOperationException>(() => FcmServiceAccount.Parse("""{"type":"authorized_user"}"""));
        Assert.Throws<InvalidOperationException>(() => FcmServiceAccount.Parse(
            """{"type":"service_account","client_email":"a@b","private_key":"nope"}"""));

        using var rsa = RSA.Create(2048);
        var insecure = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["type"] = "service_account", ["client_email"] = "a@b", ["private_key"] = rsa.ExportPkcs8PrivateKeyPem(),
            ["token_uri"] = "http://oauth2.googleapis.com/token"
        });
        Assert.Throws<InvalidOperationException>(() => FcmServiceAccount.Parse(insecure));
    }

    /// <summary>The JWT's three parts, decoded.</summary>
    internal static (JsonElement Header, JsonElement Claims, byte[] SigningInput, byte[] Signature) Split(string jwt)
    {
        var parts = jwt.Split('.');
        Assert.Equal(3, parts.Length);

        return (
            JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0])).RootElement.Clone(),
            JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1])).RootElement.Clone(),
            Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"),
            Base64Url.DecodeFromChars(parts[2]));
    }
}
