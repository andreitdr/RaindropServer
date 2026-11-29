using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace PushGateway.Tokens;

/// <summary>
/// Seals a <see cref="DeviceTarget"/> into a gateway token and opens it again: AES-256-GCM under the
/// gateway's own secret, so a Raindrop server holding the token learns nothing about the device and
/// cannot forge or alter one.
/// </summary>
/// <remarks>
/// Layout (then base64url without padding):
/// <c>version (1 byte, 0x01) ‖ nonce (12) ‖ ciphertext ‖ tag (16)</c>, with the plaintext
/// <c>platform (1) ‖ app id length (1) ‖ app id (UTF-8) ‖ platform token (UTF-8)</c> and the
/// associated data <see cref="AssociatedData"/> followed by the version byte. The nonce is random, so
/// registering the same device twice gives two different tokens that open to the same device; at the
/// rate phones register, a random 96-bit nonce stays far inside GCM's limits for one key.
/// </remarks>
public sealed class GatewayTokenSealer
{
    /// <summary>The token format this gateway writes and the only one it opens.</summary>
    public const byte Version = 1;

    /// <summary>The secret's required length: AES-256.</summary>
    public const int SecretBytes = 32;

    /// <summary>The longest gateway token accepted, in characters. Far above any real one.</summary>
    public const int MaximumTokenChars = 8192;

    /// <summary>The longest app id that fits the one-byte length.</summary>
    public const int MaximumAppIdBytes = 255;

    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private const int HeaderBytes = 1;

    /// <summary>Binds a token to this purpose, so the secret cannot be confused with anything else's.</summary>
    private static readonly byte[] AssociatedData = [.. "raindrop-push-gateway/token"u8, Version];

    private readonly byte[] _secret;

    /// <exception cref="ArgumentException">The secret is not <see cref="SecretBytes"/> long.</exception>
    public GatewayTokenSealer(ReadOnlySpan<byte> secret)
    {
        if (secret.Length != SecretBytes)
            throw new ArgumentException($"The gateway secret must be {SecretBytes} bytes.", nameof(secret));

        _secret = secret.ToArray();
    }

    /// <summary>Seals <paramref name="target"/> into a new gateway token.</summary>
    /// <exception cref="ArgumentException">The app id or token is empty, or the app id is too long.</exception>
    public string Seal(DeviceTarget target)
    {
        var appId = Encoding.UTF8.GetBytes(target.AppId);
        var token = Encoding.UTF8.GetBytes(target.Token);

        if (appId.Length is 0 or > MaximumAppIdBytes)
            throw new ArgumentException($"The app id must be 1 to {MaximumAppIdBytes} bytes.", nameof(target));

        if (token.Length == 0)
            throw new ArgumentException("The platform token must not be empty.", nameof(target));

        var plaintext = new byte[2 + appId.Length + token.Length];
        plaintext[0] = (byte)target.Platform;
        plaintext[1] = (byte)appId.Length;
        appId.CopyTo(plaintext, 2);
        token.CopyTo(plaintext, 2 + appId.Length);

        var sealedBytes = new byte[HeaderBytes + NonceBytes + plaintext.Length + TagBytes];
        sealedBytes[0] = Version;
        var nonce = sealedBytes.AsSpan(HeaderBytes, NonceBytes);
        RandomNumberGenerator.Fill(nonce);

        using (var aes = new AesGcm(_secret, TagBytes))
            aes.Encrypt(nonce, plaintext,
                sealedBytes.AsSpan(HeaderBytes + NonceBytes, plaintext.Length),
                sealedBytes.AsSpan(sealedBytes.Length - TagBytes),
                AssociatedData);

        CryptographicOperations.ZeroMemory(plaintext);

        return Base64Url.EncodeToString(sealedBytes);
    }

    /// <summary>
    /// Opens a gateway token. False for anything that is not one this gateway sealed, unchanged: bad
    /// encoding, a truncated or altered token, another format version, or another secret.
    /// </summary>
    public bool TryOpen(string? gatewayToken, [NotNullWhen(true)] out DeviceTarget? target)
    {
        target = null;

        if (string.IsNullOrEmpty(gatewayToken) || gatewayToken.Length > MaximumTokenChars)
            return false;

        byte[] sealedBytes;

        try
        {
            sealedBytes = Base64Url.DecodeFromChars(gatewayToken);
        }
        catch (FormatException)
        {
            return false;
        }

        // The smallest plaintext is a platform, a length, one app id byte and one token byte.
        if (sealedBytes.Length < HeaderBytes + NonceBytes + 4 + TagBytes || sealedBytes[0] != Version)
            return false;

        var cipherLength = sealedBytes.Length - HeaderBytes - NonceBytes - TagBytes;
        var plaintext = new byte[cipherLength];

        try
        {
            using var aes = new AesGcm(_secret, TagBytes);
            aes.Decrypt(
                sealedBytes.AsSpan(HeaderBytes, NonceBytes),
                sealedBytes.AsSpan(HeaderBytes + NonceBytes, cipherLength),
                sealedBytes.AsSpan(sealedBytes.Length - TagBytes),
                plaintext,
                AssociatedData);
        }
        catch (AuthenticationTagMismatchException)
        {
            return false;
        }

        try
        {
            var platform = (PushPlatform)plaintext[0];
            var appIdLength = plaintext[1];

            if (!Enum.IsDefined(platform) || appIdLength == 0 || 2 + appIdLength >= plaintext.Length)
                return false;

            var strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
            target = new DeviceTarget(
                platform,
                strict.GetString(plaintext, 2, appIdLength),
                strict.GetString(plaintext, 2 + appIdLength, plaintext.Length - 2 - appIdLength));

            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}
