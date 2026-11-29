using System.Collections;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using PushGateway.Tokens;

namespace PushGateway;

/// <summary>
/// Everything the push gateway is configured with: the <c>Gateway</c> section of
/// <c>appsettings.json</c>, overridden by <c>RAINDROP_GATEWAY_*</c> environment variables
/// (<see cref="Load"/>), then checked by <see cref="Validate()"/> before anything starts.
/// </summary>
public sealed partial class GatewayOptions
{
    /// <summary>The configuration section the gateway's settings live in.</summary>
    public const string SectionName = "Gateway";

    /// <summary>
    /// Where Kestrel listens, separated by semicolons. Plain HTTP by default: the gateway is meant to sit
    /// behind the publisher's TLS-terminating proxy or load balancer.
    /// </summary>
    public string Urls { get; set; } = "http://0.0.0.0:8080";

    /// <summary>
    /// The 32-byte AES-256-GCM key that seals gateway tokens, as base64. Every token ever issued opens
    /// only under this key, so changing it makes every registration invalid at once.
    /// </summary>
    public string Secret { get; set; } = "";

    /// <summary>Apple's push service. Leave every field empty to run without it.</summary>
    public ApnsOptions Apns { get; set; } = new();

    /// <summary>Firebase Cloud Messaging. Leave every field empty to run without it.</summary>
    public FcmOptions Fcm { get; set; } = new();

    /// <summary>How hard any one caller may push.</summary>
    public RateLimitOptions RateLimits { get; set; } = new();

    /// <summary>
    /// Proxies (addresses or CIDR networks) whose <c>X-Forwarded-For</c> is believed, so per-IP limits
    /// count the real caller rather than the proxy. Empty: the connection's own address is the caller.
    /// </summary>
    public string[] TrustedProxies { get; set; } = [];

    /// <summary>Problems found while reading environment overrides, reported by <see cref="Validate()"/>.</summary>
    internal List<string> EnvironmentErrors { get; } = [];

    /// <summary>Things worth saying at startup that do not stop the gateway.</summary>
    public List<string> Warnings { get; } = [];

    /// <summary>The decoded <see cref="Secret"/>. Call only after <see cref="Validate()"/>.</summary>
    public byte[] SecretBytes() => Convert.FromBase64String(Secret.Trim());

    /// <summary>Resolves a configured path the way the server does: relative to the executable.</summary>
    public static string ResolvePath(string path) => Path.GetFullPath(path.Trim(), AppContext.BaseDirectory);

    // ── Loading ──────────────────────────────────────────────────────────────

    /// <summary>Every environment variable the gateway reads, and which setting each one stands in for.</summary>
    public static readonly IReadOnlyDictionary<string, string> KnownVariables = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["RAINDROP_GATEWAY_URLS"] = "urls",
        ["RAINDROP_GATEWAY_SECRET"] = "secret",
        ["RAINDROP_GATEWAY_APNS_KEY_ID"] = "apns.keyId",
        ["RAINDROP_GATEWAY_APNS_TEAM_ID"] = "apns.teamId",
        ["RAINDROP_GATEWAY_APNS_KEY_PATH"] = "apns.keyPath",
        ["RAINDROP_GATEWAY_APNS_BUNDLE_ID"] = "apns.bundleId",
        ["RAINDROP_GATEWAY_APNS_SANDBOX"] = "apns.sandbox",
        ["RAINDROP_GATEWAY_FCM_SERVICE_ACCOUNT_PATH"] = "fcm.serviceAccountPath",
        ["RAINDROP_GATEWAY_FCM_PROJECT_ID"] = "fcm.projectId",
        ["RAINDROP_GATEWAY_REGISTER_PER_IP_PER_MINUTE"] = "rateLimits.registerPerIpPerMinute",
        ["RAINDROP_GATEWAY_PUSH_PER_IP_PER_MINUTE"] = "rateLimits.pushPerIpPerMinute",
        ["RAINDROP_GATEWAY_PUSH_PER_TOKEN_PER_MINUTE"] = "rateLimits.pushPerTokenPerMinute",
        ["RAINDROP_GATEWAY_TRUSTED_PROXIES"] = "trustedProxies"
    };

    /// <summary>
    /// Reads the <c>Gateway</c> section of <paramref name="configuration"/>, then applies every
    /// <c>RAINDROP_GATEWAY_*</c> variable in <paramref name="environment"/> over it.
    /// </summary>
    public static GatewayOptions Load(IConfiguration configuration, IDictionary environment)
    {
        var options = new GatewayOptions();
        configuration.GetSection(SectionName).Bind(options);
        options.ApplyEnvironment(environment);
        return options;
    }

    private void ApplyEnvironment(IDictionary environment)
    {
        foreach (var name in environment.Keys.OfType<string>())
            if (name.StartsWith("RAINDROP_GATEWAY_", StringComparison.Ordinal) && !KnownVariables.ContainsKey(name))
                Warnings.Add($"{name} is not a variable the push gateway reads.");

        Urls = Text(environment, "RAINDROP_GATEWAY_URLS") ?? Urls;
        Secret = Text(environment, "RAINDROP_GATEWAY_SECRET") ?? Secret;
        Apns.KeyId = Text(environment, "RAINDROP_GATEWAY_APNS_KEY_ID") ?? Apns.KeyId;
        Apns.TeamId = Text(environment, "RAINDROP_GATEWAY_APNS_TEAM_ID") ?? Apns.TeamId;
        Apns.KeyPath = Text(environment, "RAINDROP_GATEWAY_APNS_KEY_PATH") ?? Apns.KeyPath;
        Apns.BundleId = Text(environment, "RAINDROP_GATEWAY_APNS_BUNDLE_ID") ?? Apns.BundleId;
        Apns.Sandbox = Flag(environment, "RAINDROP_GATEWAY_APNS_SANDBOX") ?? Apns.Sandbox;
        Fcm.ServiceAccountPath = Text(environment, "RAINDROP_GATEWAY_FCM_SERVICE_ACCOUNT_PATH") ?? Fcm.ServiceAccountPath;
        Fcm.ProjectId = Text(environment, "RAINDROP_GATEWAY_FCM_PROJECT_ID") ?? Fcm.ProjectId;
        RateLimits.RegisterPerIpPerMinute =
            Number(environment, "RAINDROP_GATEWAY_REGISTER_PER_IP_PER_MINUTE") ?? RateLimits.RegisterPerIpPerMinute;
        RateLimits.PushPerIpPerMinute =
            Number(environment, "RAINDROP_GATEWAY_PUSH_PER_IP_PER_MINUTE") ?? RateLimits.PushPerIpPerMinute;
        RateLimits.PushPerTokenPerMinute =
            Number(environment, "RAINDROP_GATEWAY_PUSH_PER_TOKEN_PER_MINUTE") ?? RateLimits.PushPerTokenPerMinute;

        var proxies = Text(environment, "RAINDROP_GATEWAY_TRUSTED_PROXIES");
        if (proxies is not null)
            TrustedProxies = proxies.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>A variable's value, or null when unset. Set but empty is treated as unset, and said.</summary>
    private string? Text(IDictionary environment, string variable)
    {
        if (environment[variable] is not string value)
            return null;

        if (!string.IsNullOrWhiteSpace(value))
            return value;

        Warnings.Add($"{variable} is set but empty, so it does not override {KnownVariables[variable]}.");
        return null;
    }

    private bool? Flag(IDictionary environment, string variable)
    {
        var value = Text(environment, variable);

        switch (value?.Trim().ToLowerInvariant())
        {
            case null:
                return null;
            case "true" or "1" or "yes" or "on":
                return true;
            case "false" or "0" or "no" or "off":
                return false;
            default:
                EnvironmentErrors.Add($"{variable}: is '{value}', which is neither true nor false.");
                return null;
        }
    }

    private int? Number(IDictionary environment, string variable)
    {
        var value = Text(environment, variable);

        if (value is null)
            return null;

        if (int.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
            return number;

        EnvironmentErrors.Add($"{variable}: is '{value}', which is not a whole number.");
        return null;
    }

    // ── Validation ───────────────────────────────────────────────────────────

    /// <summary>Throws with every problem found, so an operator with three mistakes hears about all three.</summary>
    /// <exception cref="InvalidOperationException">At least one setting is missing or malformed.</exception>
    public void Validate()
    {
        var errors = Problems();

        if (errors.Count == 0)
            return;

        throw new InvalidOperationException(errors.Count == 1
            ? errors[0]
            : $"{errors.Count} settings are wrong:{Environment.NewLine}" +
              string.Join(Environment.NewLine, errors.Select(error => $"  - {error}")));
    }

    /// <summary>Every setting the gateway cannot run with, one line each, named as in the configuration.</summary>
    public IReadOnlyList<string> Problems()
    {
        var errors = new List<string>(EnvironmentErrors);

        ValidateSecret(errors);

        if (string.IsNullOrWhiteSpace(Urls))
            errors.Add("urls: is required: it is where the gateway listens.");

        if (Apns.IsConfigured)
            Apns.Validate(errors);

        if (Fcm.IsConfigured)
            Fcm.Validate(errors);

        RateLimits.Validate(errors);

        foreach (var proxy in TrustedProxies)
            if (!IPAddress.TryParse(proxy, out _) && !IPNetwork.TryParse(proxy, out _))
                errors.Add($"trustedProxies: '{proxy}' is neither an IP address nor a CIDR network.");

        return errors;
    }

    private void ValidateSecret(List<string> errors)
    {
        const string remedy = "Generate one with: openssl rand -base64 32";

        if (string.IsNullOrWhiteSpace(Secret))
        {
            errors.Add($"secret: is required: it seals every gateway token. {remedy}");
            return;
        }

        byte[] bytes;

        try
        {
            bytes = Convert.FromBase64String(Secret.Trim());
        }
        catch (FormatException)
        {
            errors.Add($"secret: is not base64. {remedy}");
            return;
        }

        if (bytes.Length != GatewayTokenSealer.SecretBytes)
            errors.Add($"secret: is {bytes.Length} bytes; it must be exactly {GatewayTokenSealer.SecretBytes}. {remedy}");
        else if (bytes.All(value => value == bytes[0]))
            errors.Add($"secret: is one byte repeated, which is a placeholder rather than a key. {remedy}");
    }

    [GeneratedRegex("^[A-Z0-9]{10}$")]
    internal static partial Regex AppleIdPattern();

    /// <summary>A bundle id or Android package name: dot-separated labels of letters, digits, '-' and '_'.</summary>
    [GeneratedRegex("^[A-Za-z0-9_-]+(\\.[A-Za-z0-9_-]+)+$")]
    internal static partial Regex AppIdPattern();

    [GeneratedRegex("^[a-z][a-z0-9-]{4,28}[a-z0-9]$")]
    internal static partial Regex FirebaseProjectPattern();
}

/// <summary>APNs token-based authentication: the .p8 signing key Apple issued for the publisher's team.</summary>
public sealed class ApnsOptions
{
    /// <summary>The key's 10-character id from Apple's developer portal.</summary>
    public string KeyId { get; set; } = "";

    /// <summary>The publisher's 10-character Apple team id.</summary>
    public string TeamId { get; set; } = "";

    /// <summary>The <c>AuthKey_XXXXXXXXXX.p8</c> file, relative to the executable.</summary>
    public string KeyPath { get; set; } = "";

    /// <summary>The app's bundle id: the <c>apns-topic</c>, and the only <c>app_id</c> APNs registrations may name.</summary>
    public string BundleId { get; set; } = "";

    /// <summary>Send to Apple's development environment (builds signed for development) instead of production.</summary>
    public bool Sandbox { get; set; }

    /// <summary>Whether anything was set at all. Nothing set means the gateway runs without APNs.</summary>
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(KeyId) || !string.IsNullOrWhiteSpace(TeamId) ||
        !string.IsNullOrWhiteSpace(KeyPath) || !string.IsNullOrWhiteSpace(BundleId);

    internal void Validate(List<string> errors)
    {
        if (!GatewayOptions.AppleIdPattern().IsMatch(KeyId.Trim()))
            errors.Add("apns.keyId: must be the 10-character key id (capital letters and digits) Apple shows for the .p8 key.");

        if (!GatewayOptions.AppleIdPattern().IsMatch(TeamId.Trim()))
            errors.Add("apns.teamId: must be the 10-character team id (capital letters and digits).");

        if (string.IsNullOrWhiteSpace(KeyPath))
            errors.Add("apns.keyPath: is required: it is the .p8 key every APNs push is signed with.");
        else if (!File.Exists(GatewayOptions.ResolvePath(KeyPath)))
            errors.Add($"apns.keyPath: '{KeyPath}' does not exist.");

        if (!GatewayOptions.AppIdPattern().IsMatch(BundleId.Trim()))
            errors.Add("apns.bundleId: must be the app's bundle id, as in com.example.raindrop.");
    }
}

/// <summary>FCM HTTP v1: a Google service account allowed to send for the publisher's Firebase project.</summary>
public sealed class FcmOptions
{
    /// <summary>The service account's JSON key file, relative to the executable.</summary>
    public string ServiceAccountPath { get; set; } = "";

    /// <summary>The Firebase project id. Read from the service-account file when left empty.</summary>
    public string ProjectId { get; set; } = "";

    /// <summary>Whether anything was set at all. Nothing set means the gateway runs without FCM.</summary>
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ServiceAccountPath) || !string.IsNullOrWhiteSpace(ProjectId);

    internal void Validate(List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(ServiceAccountPath))
            errors.Add("fcm.serviceAccountPath: is required: it is the key every FCM request is authorised with.");
        else if (!File.Exists(GatewayOptions.ResolvePath(ServiceAccountPath)))
            errors.Add($"fcm.serviceAccountPath: '{ServiceAccountPath}' does not exist.");

        if (!string.IsNullOrWhiteSpace(ProjectId) && !GatewayOptions.FirebaseProjectPattern().IsMatch(ProjectId.Trim()))
            errors.Add($"fcm.projectId: '{ProjectId}' is not a Firebase project id.");
    }
}

/// <summary>
/// Sliding one-minute windows. Per IP counts the caller's address (an IPv6 caller by its /64); per token
/// counts the device a gateway token opens to, however many tokens were issued for it.
/// </summary>
public sealed class RateLimitOptions
{
    /// <summary>Registrations one address may make a minute. Phones register a handful of times a day.</summary>
    public int RegisterPerIpPerMinute { get; set; } = 20;

    /// <summary>
    /// Pushes one address may send a minute. One Raindrop server pushes for all its members from one
    /// address, so this is generous; it exists to stop a flood, not a busy server.
    /// </summary>
    public int PushPerIpPerMinute { get; set; } = 6000;

    /// <summary>Pushes one device may receive a minute.</summary>
    public int PushPerTokenPerMinute { get; set; } = 60;

    internal void Validate(List<string> errors)
    {
        Range(errors, "rateLimits.registerPerIpPerMinute", RegisterPerIpPerMinute);
        Range(errors, "rateLimits.pushPerIpPerMinute", PushPerIpPerMinute);
        Range(errors, "rateLimits.pushPerTokenPerMinute", PushPerTokenPerMinute);
    }

    private static void Range(List<string> errors, string setting, int value)
    {
        if (value is < 1 or > 1_000_000)
            errors.Add($"{setting}: is {value}; it must be between 1 and 1000000.");
    }
}
