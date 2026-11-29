using System.Security.Cryptography;
using System.Text.Json;

namespace PushGateway.Fcm;

/// <summary>The parts of a Google service-account JSON key the gateway uses.</summary>
public sealed class FcmServiceAccount : IDisposable
{
    /// <summary>Google's OAuth2 token endpoint, used when the file names none.</summary>
    public const string DefaultTokenUri = "https://oauth2.googleapis.com/token";

    private FcmServiceAccount(string clientEmail, RSA privateKey, Uri tokenUri, string projectId)
    {
        ClientEmail = clientEmail;
        PrivateKey = privateKey;
        TokenUri = tokenUri;
        ProjectId = projectId;
    }

    /// <summary>The account's address: the assertion's issuer.</summary>
    public string ClientEmail { get; }

    /// <summary>The RSA key the assertion is signed with.</summary>
    public RSA PrivateKey { get; }

    /// <summary>Where the signed assertion is exchanged for an access token.</summary>
    public Uri TokenUri { get; }

    /// <summary>The project the file belongs to.</summary>
    public string ProjectId { get; }

    /// <summary>Reads a service-account key file.</summary>
    /// <exception cref="InvalidOperationException">The file is not a service-account key.</exception>
    public static FcmServiceAccount Parse(string json)
    {
        const string setting = "fcm.serviceAccountPath";
        JsonDocument document;

        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException($"{setting}: is not JSON.", exception);
        }

        using (document)
        {
            var root = document.RootElement;

            string? Read(string name) =>
                root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;

            if (Read("type") != "service_account")
                throw new InvalidOperationException($"{setting}: is not a service-account key (its \"type\" is not \"service_account\").");

            var email = Read("client_email");
            var pem = Read("private_key");

            if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(pem))
                throw new InvalidOperationException($"{setting}: has no client_email or private_key.");

            var tokenUriText = Read("token_uri") ?? DefaultTokenUri;

            if (!Uri.TryCreate(tokenUriText, UriKind.Absolute, out var tokenUri) || tokenUri.Scheme != Uri.UriSchemeHttps)
                throw new InvalidOperationException($"{setting}: its token_uri is not an https address.");

            var rsa = RSA.Create();

            try
            {
                rsa.ImportFromPem(pem);
            }
            catch (ArgumentException exception)
            {
                rsa.Dispose();
                throw new InvalidOperationException($"{setting}: its private_key is not a PEM RSA key.", exception);
            }

            return new FcmServiceAccount(email, rsa, tokenUri, Read("project_id") ?? "");
        }
    }

    /// <inheritdoc />
    public void Dispose() => PrivateKey.Dispose();
}
