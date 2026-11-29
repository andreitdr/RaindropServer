using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PushGateway.Apns;
using PushGateway.Fcm;

namespace PushGateway.Tests;

/// <summary>One request the gateway sent upstream, read in full before the handler answered.</summary>
public sealed record UpstreamRequest(
    HttpMethod Method,
    Uri Uri,
    Version Version,
    Dictionary<string, string> Headers,
    string? ContentType,
    string Body)
{
    public string Header(string name) => Headers.TryGetValue(name, out var value) ? value : "";

    public JsonElement Json() => JsonDocument.Parse(Body).RootElement.Clone();
}

/// <summary>
/// Stands in for APNs, FCM and Google's token endpoint: records every request and answers through
/// <see cref="Respond"/>, which by default grants an access token and accepts every push.
/// </summary>
public sealed class FakeUpstream : HttpMessageHandler
{
    public const string AccessToken = "ya29.test-access-token";

    public ConcurrentQueue<UpstreamRequest> Requests { get; } = new();

    public Func<UpstreamRequest, HttpResponseMessage> Respond { get; set; } = Default;

    public IReadOnlyList<UpstreamRequest> To(string host) => Requests.Where(request => request.Uri.Host == host).ToList();

    public static HttpResponseMessage Default(UpstreamRequest request) =>
        request.Uri.Host == "oauth2.googleapis.com"
            ? Answer(HttpStatusCode.OK, $$"""{"access_token":"{{AccessToken}}","expires_in":3599,"token_type":"Bearer"}""")
            : Answer(HttpStatusCode.OK, request.Uri.Host.Contains("push.apple.com") ? "" : """{"name":"projects/p/messages/1"}""");

    public static HttpResponseMessage Answer(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers.ToDictionary(header => header.Key.ToLowerInvariant(), header => string.Join(",", header.Value));
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var recorded = new UpstreamRequest(request.Method, request.RequestUri!, request.Version, headers,
            request.Content?.Headers.ContentType?.MediaType, body);
        Requests.Enqueue(recorded);
        return Respond(recorded);
    }

    // Shared by both named clients; the factory must not dispose it between tests' requests.
    protected override void Dispose(bool disposing)
    {
    }
}

/// <summary>A clock the test moves by hand.</summary>
public sealed class ManualClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;
}

/// <summary>Collects every log line at every level, with its exception, so a test can look for leaks.</summary>
public sealed class LogSink : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(LogSink sink, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            sink.Lines.Enqueue($"{logLevel} {category}: {formatter(state, exception)} {exception}");
    }
}

/// <summary>The gateway hosted in memory, with throwaway keys and every upstream faked.</summary>
public sealed class GatewayHarness : IAsyncDisposable
{
    public const string BundleId = "com.example.raindrop";
    public const string PackageName = "com.example.raindrop.android";
    public const string FirebaseProject = "raindrop-test";
    public const string ApnsKeyId = "ABC123DEFG";
    public const string ApnsTeamId = "TEAM123456";

    /// <summary>A 32-byte APNs device token, as an iPhone reports it.</summary>
    public static readonly string ApnsDeviceToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    /// <summary>An FCM registration token's shape.</summary>
    public static readonly string FcmDeviceToken =
        "fcm1:" + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(105));

    private readonly string _directory;

    private GatewayHarness(WebApplication app, string directory, GatewayOptions options, ECDsa apnsKey, RSA fcmKey,
        FakeUpstream upstream, ManualClock clock, LogSink logs)
    {
        App = app;
        Upstream = upstream;
        Clock = clock;
        Logs = logs;
        _directory = directory;
        Options = options;
        ApnsKey = apnsKey;
        FcmKey = fcmKey;
        Client = app.GetTestClient();
    }

    public WebApplication App { get; }

    public HttpClient Client { get; }

    public GatewayOptions Options { get; }

    public ECDsa ApnsKey { get; }

    public RSA FcmKey { get; }

    public FakeUpstream Upstream { get; }

    public ManualClock Clock { get; }

    public LogSink Logs { get; }

    public TestServer Server => App.GetTestServer();

    /// <summary>
    /// Writes a .p8 key and a service-account file to a temporary folder, configures both providers
    /// (unless told not to), lets <paramref name="configure"/> change anything, and starts the gateway.
    /// </summary>
    public static async Task<GatewayHarness> StartAsync(
        Action<GatewayOptions>? configure = null, bool apns = true, bool fcm = true)
    {
        var directory = Path.Combine(Path.GetTempPath(), "raindrop-gateway-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);

        var apnsKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var keyPath = Path.Combine(directory, $"AuthKey_{ApnsKeyId}.p8");
        await File.WriteAllTextAsync(keyPath, apnsKey.ExportPkcs8PrivateKeyPem());

        var fcmKey = RSA.Create(2048);
        var accountPath = Path.Combine(directory, "service-account.json");
        await File.WriteAllTextAsync(accountPath, JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["type"] = "service_account",
            ["project_id"] = FirebaseProject,
            ["private_key_id"] = "0123456789abcdef",
            ["private_key"] = fcmKey.ExportPkcs8PrivateKeyPem(),
            ["client_email"] = $"gateway@{FirebaseProject}.iam.gserviceaccount.com",
            ["token_uri"] = FcmServiceAccount.DefaultTokenUri
        }));

        var options = new GatewayOptions { Secret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) };

        if (apns)
            options.Apns = new ApnsOptions
            {
                KeyId = ApnsKeyId, TeamId = ApnsTeamId, KeyPath = keyPath, BundleId = BundleId, Sandbox = true
            };

        if (fcm)
            options.Fcm = new FcmOptions { ServiceAccountPath = accountPath };

        configure?.Invoke(options);

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        var logs = new LogSink();
        builder.Logging.AddProvider(logs);
        builder.Logging.AddFilter<LogSink>(null, LogLevel.Trace);

        var upstream = new FakeUpstream();
        var clock = new ManualClock();

        var app = GatewayApp.Build(builder, options, services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddHttpClient(ApnsSender.ClientName).ConfigurePrimaryHttpMessageHandler(() => upstream);
            services.AddHttpClient(FcmSender.ClientName).ConfigurePrimaryHttpMessageHandler(() => upstream);
        });

        await app.StartAsync();

        return new GatewayHarness(app, directory, options, apnsKey, fcmKey, upstream, clock, logs);
    }

    public async Task<HttpResponseMessage> PostRegisterAsync(string platform, string token, string appId) =>
        await Client.PostAsJsonAsync("/v1/register",
            new Dictionary<string, string> { ["platform"] = platform, ["platform_token"] = token, ["app_id"] = appId });

    /// <summary>Registers and returns the gateway token, failing the test if registration did not succeed.</summary>
    public async Task<string> RegisterAsync(string platform, string token, string appId)
    {
        using var response = await PostRegisterAsync(platform, token, appId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.GetProperty("gateway_token").GetString()!;
    }

    public Task<string> RegisterApnsAsync() => RegisterAsync("apns", ApnsDeviceToken, BundleId);

    public Task<string> RegisterFcmAsync() => RegisterAsync("fcm", FcmDeviceToken, PackageName);

    public async Task<HttpResponseMessage> PushAsync(string gatewayToken, string payload, string? collapseId = "channel-1", string kind = "message")
    {
        var body = new Dictionary<string, string?>
        {
            ["gateway_token"] = gatewayToken, ["payload"] = payload, ["collapse_id"] = collapseId, ["kind"] = kind
        };
        return await Client.PostAsJsonAsync("/v1/push", body);
    }

    public static async Task<string?> ErrorOf(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync();
        await App.DisposeAsync();
        ApnsKey.Dispose();
        FcmKey.Dispose();

        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
