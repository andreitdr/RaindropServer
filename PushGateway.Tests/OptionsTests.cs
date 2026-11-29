using System.Collections;
using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;

namespace PushGateway.Tests;

/// <summary>What the gateway makes of its configuration, and what it refuses to start with.</summary>
public sealed class OptionsTests
{
    private static readonly string GoodSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static GatewayOptions Load(Dictionary<string, string?>? settings = null, Dictionary<string, string>? environment = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings ?? []).Build();
        return GatewayOptions.Load(configuration, new Hashtable(environment ?? []));
    }

    [Fact]
    public void A_secret_alone_is_enough_to_start_with_no_providers()
    {
        var options = Load(environment: new() { ["RAINDROP_GATEWAY_SECRET"] = GoodSecret });

        Assert.Empty(options.Problems());
        Assert.False(options.Apns.IsConfigured);
        Assert.False(options.Fcm.IsConfigured);
    }

    [Theory]
    [InlineData("", "is required")]
    [InlineData("not base64 at all", "is not base64")]
    [InlineData("AAECAwQFBgcICQoLDA0ODw==", "is 16 bytes")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=", "one byte repeated")]
    public void A_bad_secret_is_refused(string secret, string message)
    {
        var options = Load(environment: secret.Length == 0 ? null : new() { ["RAINDROP_GATEWAY_SECRET"] = secret });

        var problem = Assert.Single(options.Problems());
        Assert.StartsWith("secret:", problem);
        Assert.Contains(message, problem);
        Assert.Throws<InvalidOperationException>(options.Validate);
    }

    [Fact]
    public void A_half_configured_provider_names_every_missing_setting()
    {
        var options = Load(new()
        {
            ["Gateway:Secret"] = GoodSecret,
            ["Gateway:Apns:BundleId"] = "com.example.raindrop",
            ["Gateway:Fcm:ProjectId"] = "Not A Project"
        });

        var problems = options.Problems();

        Assert.Contains(problems, problem => problem.StartsWith("apns.keyId:", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.StartsWith("apns.teamId:", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.StartsWith("apns.keyPath:", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.StartsWith("fcm.serviceAccountPath:", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.StartsWith("fcm.projectId:", StringComparison.Ordinal));
        Assert.DoesNotContain(problems, problem => problem.StartsWith("apns.bundleId:", StringComparison.Ordinal));

        var thrown = Assert.Throws<InvalidOperationException>(options.Validate);
        Assert.Contains("5 settings are wrong", thrown.Message);
    }

    [Fact]
    public void Environment_variables_override_the_file()
    {
        var options = Load(
            new()
            {
                ["Gateway:Secret"] = "file secret",
                ["Gateway:Apns:Sandbox"] = "false",
                ["Gateway:RateLimits:PushPerTokenPerMinute"] = "5"
            },
            new()
            {
                ["RAINDROP_GATEWAY_SECRET"] = GoodSecret,
                ["RAINDROP_GATEWAY_URLS"] = "http://127.0.0.1:9000",
                ["RAINDROP_GATEWAY_APNS_KEY_ID"] = "ABC123DEFG",
                ["RAINDROP_GATEWAY_APNS_TEAM_ID"] = "TEAM123456",
                ["RAINDROP_GATEWAY_APNS_KEY_PATH"] = "/keys/AuthKey.p8",
                ["RAINDROP_GATEWAY_APNS_BUNDLE_ID"] = "com.example.raindrop",
                ["RAINDROP_GATEWAY_APNS_SANDBOX"] = "yes",
                ["RAINDROP_GATEWAY_FCM_SERVICE_ACCOUNT_PATH"] = "/keys/fcm.json",
                ["RAINDROP_GATEWAY_FCM_PROJECT_ID"] = "raindrop-app",
                ["RAINDROP_GATEWAY_REGISTER_PER_IP_PER_MINUTE"] = "7",
                ["RAINDROP_GATEWAY_PUSH_PER_IP_PER_MINUTE"] = "800",
                ["RAINDROP_GATEWAY_PUSH_PER_TOKEN_PER_MINUTE"] = "9",
                ["RAINDROP_GATEWAY_TRUSTED_PROXIES"] = "10.0.0.0/8, 192.0.2.1"
            });

        Assert.Equal(GoodSecret, options.Secret);
        Assert.Equal("http://127.0.0.1:9000", options.Urls);
        Assert.Equal("ABC123DEFG", options.Apns.KeyId);
        Assert.Equal("TEAM123456", options.Apns.TeamId);
        Assert.Equal("/keys/AuthKey.p8", options.Apns.KeyPath);
        Assert.Equal("com.example.raindrop", options.Apns.BundleId);
        Assert.True(options.Apns.Sandbox);
        Assert.Equal("/keys/fcm.json", options.Fcm.ServiceAccountPath);
        Assert.Equal("raindrop-app", options.Fcm.ProjectId);
        Assert.Equal(7, options.RateLimits.RegisterPerIpPerMinute);
        Assert.Equal(800, options.RateLimits.PushPerIpPerMinute);
        Assert.Equal(9, options.RateLimits.PushPerTokenPerMinute);
        Assert.Equal(["10.0.0.0/8", "192.0.2.1"], options.TrustedProxies);
    }

    [Fact]
    public void Malformed_unknown_and_empty_variables_are_reported()
    {
        var options = Load(environment: new()
        {
            ["RAINDROP_GATEWAY_SECRET"] = GoodSecret,
            ["RAINDROP_GATEWAY_APNS_SANDBOX"] = "maybe",
            ["RAINDROP_GATEWAY_PUSH_PER_IP_PER_MINUTE"] = "lots",
            ["RAINDROP_GATEWAY_APNS_KEYID"] = "ABC123DEFG",
            ["RAINDROP_GATEWAY_FCM_PROJECT_ID"] = " ",
            ["RAINDROP_GATEWAY_TRUSTED_PROXIES"] = "proxy.example.com"
        });

        var problems = options.Problems();
        Assert.Contains(problems, problem => problem.StartsWith("RAINDROP_GATEWAY_APNS_SANDBOX:", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.StartsWith("RAINDROP_GATEWAY_PUSH_PER_IP_PER_MINUTE:", StringComparison.Ordinal));
        Assert.Contains(problems, problem => problem.StartsWith("trustedProxies:", StringComparison.Ordinal));
        Assert.Contains(options.Warnings, warning => warning.StartsWith("RAINDROP_GATEWAY_APNS_KEYID", StringComparison.Ordinal));
        Assert.Contains(options.Warnings, warning => warning.StartsWith("RAINDROP_GATEWAY_FCM_PROJECT_ID is set but empty", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1_000_001)]
    public void Rate_limits_must_be_positive_and_sane(int value)
    {
        var options = Load(environment: new()
        {
            ["RAINDROP_GATEWAY_SECRET"] = GoodSecret,
            ["RAINDROP_GATEWAY_PUSH_PER_TOKEN_PER_MINUTE"] = value.ToString(System.Globalization.CultureInfo.InvariantCulture)
        });

        // A negative number is not a whole number to the parser, so it is reported as malformed instead.
        Assert.Single(options.Problems());
    }

    [Fact]
    public void The_shipped_appsettings_has_every_setting_and_starts_nothing_without_a_secret()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
        var configuration = new ConfigurationBuilder().AddJsonFile(path).Build();
        var options = GatewayOptions.Load(configuration, new Hashtable());

        Assert.False(options.Apns.IsConfigured);
        Assert.False(options.Fcm.IsConfigured);
        Assert.Equal(60, options.RateLimits.PushPerTokenPerMinute);
        Assert.Contains(options.Problems(), problem => problem.StartsWith("secret:", StringComparison.Ordinal));
    }
}
