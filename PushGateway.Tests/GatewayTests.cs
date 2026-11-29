using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using PushGateway.Tokens;

namespace PushGateway.Tests;

/// <summary>The gateway end to end, in memory, against fake APNs, FCM and Google OAuth.</summary>
public sealed class GatewayTests
{
    private static readonly string Payload = Convert.ToBase64String(RandomNumberGenerator.GetBytes(300));

    // ── Registration ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Registration_returns_a_token_that_opens_to_the_device_and_hides_it()
    {
        await using var gateway = await GatewayHarness.StartAsync();

        var token = await gateway.RegisterApnsAsync();
        var sealer = new GatewayTokenSealer(gateway.Options.SecretBytes());

        Assert.True(sealer.TryOpen(token, out var target));
        Assert.Equal(PushPlatform.Apns, target.Platform);
        Assert.Equal(GatewayHarness.BundleId, target.AppId);
        Assert.Equal(GatewayHarness.ApnsDeviceToken.ToLowerInvariant(), target.Token); // sent the way Apple wants it
        Assert.DoesNotContain(GatewayHarness.ApnsDeviceToken, token, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("""{"platform":"gcm","platform_token":"0123456789abcdef0123456789abcdef","app_id":"com.example.raindrop"}""", 400, "invalid_platform")]
    [InlineData("""{"platform":"apns","platform_token":"not-hex-not-hex-not-hex-not-hex-","app_id":"com.example.raindrop"}""", 400, "invalid_platform_token")]
    [InlineData("""{"platform":"apns","platform_token":"0123","app_id":"com.example.raindrop"}""", 400, "invalid_platform_token")]
    [InlineData("""{"platform":"fcm","platform_token":"has spaces in it which tokens never do","app_id":"com.example.raindrop"}""", 400, "invalid_platform_token")]
    [InlineData("""{"platform":"apns","platform_token":"0123456789abcdef0123456789abcdef","app_id":"no-dots"}""", 400, "invalid_app_id")]
    [InlineData("""{"platform":"apns","platform_token":"0123456789abcdef0123456789abcdef","app_id":"com.someone.else"}""", 400, "unknown_app")]
    [InlineData("""{"platform":"apns",""", 400, "invalid_request")]
    [InlineData("""null""", 400, "invalid_request")]
    public async Task Bad_registrations_are_refused(string body, int status, string error)
    {
        await using var gateway = await GatewayHarness.StartAsync();

        using var response = await gateway.Client.PostAsync("/v1/register", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal(error, await GatewayHarness.ErrorOf(response));
    }

    [Fact]
    public async Task A_body_that_is_not_json_is_refused()
    {
        await using var gateway = await GatewayHarness.StartAsync();

        using var response = await gateway.Client.PostAsync("/v1/register", new StringContent("platform=apns"));

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    // ── Unconfigured providers ───────────────────────────────────────────────

    [Fact]
    public async Task An_unconfigured_provider_answers_503_for_registration_and_push()
    {
        await using var gateway = await GatewayHarness.StartAsync(fcm: false);

        using var register = await gateway.PostRegisterAsync("fcm", GatewayHarness.FcmDeviceToken, GatewayHarness.PackageName);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, register.StatusCode);
        Assert.Equal("provider_unavailable", await GatewayHarness.ErrorOf(register));

        // A token sealed while FCM was configured, pushed after it was taken away.
        var sealer = new GatewayTokenSealer(gateway.Options.SecretBytes());
        var token = sealer.Seal(new DeviceTarget(PushPlatform.Fcm, GatewayHarness.PackageName, GatewayHarness.FcmDeviceToken));
        using var push = await gateway.PushAsync(token, Payload);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, push.StatusCode);
        Assert.Equal("provider_unavailable", await GatewayHarness.ErrorOf(push));
        Assert.Empty(gateway.Upstream.Requests);

        var health = await gateway.Client.GetFromJsonAsync<JsonElement>("/v1/health");
        Assert.True(health.GetProperty("apns").GetBoolean());
        Assert.False(health.GetProperty("fcm").GetBoolean());
    }

    // ── APNs request shape ───────────────────────────────────────────────────

    [Fact]
    public async Task An_apns_message_is_an_http2_mutable_alert_with_the_payload_under_rd()
    {
        await using var gateway = await GatewayHarness.StartAsync();
        var token = await gateway.RegisterApnsAsync();

        using var response = await gateway.PushAsync(token, Payload, collapseId: "chan-42");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var request = Assert.Single(gateway.Upstream.Requests);

        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(new Uri($"https://api.sandbox.push.apple.com/3/device/{GatewayHarness.ApnsDeviceToken.ToLowerInvariant()}"), request.Uri);
        Assert.Equal(HttpVersion.Version20, request.Version);
        Assert.Equal("application/json", request.ContentType);
        Assert.Equal(GatewayHarness.BundleId, request.Header("apns-topic"));
        Assert.Equal("alert", request.Header("apns-push-type"));
        Assert.Equal("10", request.Header("apns-priority"));
        Assert.Equal("chan-42", request.Header("apns-collapse-id"));

        var authorization = request.Header("authorization");
        Assert.StartsWith("bearer ", authorization);
        var (header, claims, signingInput, signature) = TokenAndSigningTests.Split(authorization["bearer ".Length..]);
        Assert.Equal(GatewayHarness.ApnsKeyId, header.GetProperty("kid").GetString());
        Assert.Equal(GatewayHarness.ApnsTeamId, claims.GetProperty("iss").GetString());
        Assert.True(gateway.ApnsKey.VerifyData(signingInput, signature, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

        var body = request.Json();
        var aps = body.GetProperty("aps");
        Assert.Equal("New message", aps.GetProperty("alert").GetProperty("body").GetString());
        Assert.Equal(1, aps.GetProperty("mutable-content").GetInt32());
        Assert.Equal("chan-42", aps.GetProperty("thread-id").GetString());
        Assert.False(aps.TryGetProperty("content-available", out _));
        Assert.Equal(Payload, body.GetProperty("rd").GetString());
        Assert.Equal("message", body.GetProperty("kind").GetString());
    }

    [Fact]
    public async Task An_apns_clear_is_a_background_push()
    {
        await using var gateway = await GatewayHarness.StartAsync();
        var token = await gateway.RegisterApnsAsync();

        using var response = await gateway.PushAsync(token, Payload, collapseId: "chan-42", kind: "clear");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var request = Assert.Single(gateway.Upstream.Requests);
        Assert.Equal("background", request.Header("apns-push-type"));
        Assert.Equal("5", request.Header("apns-priority"));
        Assert.Equal("", request.Header("apns-collapse-id"));

        var body = request.Json();
        var aps = body.GetProperty("aps");
        Assert.Equal(1, aps.GetProperty("content-available").GetInt32());
        Assert.False(aps.TryGetProperty("alert", out _));
        Assert.False(aps.TryGetProperty("mutable-content", out _));
        Assert.Equal(Payload, body.GetProperty("rd").GetString());
        Assert.Equal("clear", body.GetProperty("kind").GetString());
    }

    [Fact]
    public async Task Apns_production_is_used_unless_sandbox_is_set()
    {
        await using var gateway = await GatewayHarness.StartAsync(options => options.Apns.Sandbox = false);
        var token = await gateway.RegisterApnsAsync();

        using var response = await gateway.PushAsync(token, Payload, collapseId: null);

        var request = Assert.Single(gateway.Upstream.Requests);
        Assert.Equal("api.push.apple.com", request.Uri.Host);
        Assert.Equal("", request.Header("apns-collapse-id"));
        Assert.False(request.Json().GetProperty("aps").TryGetProperty("thread-id", out _));
    }

    [Fact]
    public async Task The_apns_provider_token_is_reused_across_pushes()
    {
        await using var gateway = await GatewayHarness.StartAsync();
        var token = await gateway.RegisterApnsAsync();

        (await gateway.PushAsync(token, Payload)).Dispose();
        gateway.Clock.Now += TimeSpan.FromMinutes(10);
        (await gateway.PushAsync(token, Payload)).Dispose();
        gateway.Clock.Now += TimeSpan.FromMinutes(45);
        (await gateway.PushAsync(token, Payload)).Dispose();

        var tokens = gateway.Upstream.Requests.Select(request => request.Header("authorization")).ToList();
        Assert.Equal(tokens[0], tokens[1]);
        Assert.NotEqual(tokens[1], tokens[2]);
    }

    // ── FCM request shape ────────────────────────────────────────────────────

    [Fact]
    public async Task An_fcm_push_is_a_high_priority_data_message_authorised_by_oauth()
    {
        await using var gateway = await GatewayHarness.StartAsync();
        var token = await gateway.RegisterFcmAsync();

        using var response = await gateway.PushAsync(token, Payload, collapseId: "chan-7");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        // First, the service account's assertion exchanged for an access token.
        var oauth = Assert.Single(gateway.Upstream.To("oauth2.googleapis.com"));
        Assert.Equal(HttpMethod.Post, oauth.Method);
        Assert.Equal("application/x-www-form-urlencoded", oauth.ContentType);
        var form = oauth.Body.Split('&').Select(pair => pair.Split('=', 2))
            .ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1]));
        Assert.Equal("urn:ietf:params:oauth:grant-type:jwt-bearer", form["grant_type"]);

        var (header, claims, signingInput, signature) = TokenAndSigningTests.Split(form["assertion"]);
        Assert.Equal("RS256", header.GetProperty("alg").GetString());
        Assert.Equal($"gateway@{GatewayHarness.FirebaseProject}.iam.gserviceaccount.com", claims.GetProperty("iss").GetString());
        Assert.Equal("https://www.googleapis.com/auth/firebase.messaging", claims.GetProperty("scope").GetString());
        Assert.Equal("https://oauth2.googleapis.com/token", claims.GetProperty("aud").GetString());
        Assert.Equal(3600, claims.GetProperty("exp").GetInt64() - claims.GetProperty("iat").GetInt64());
        Assert.True(gateway.FcmKey.VerifyData(signingInput, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

        // Then the message itself.
        var send = Assert.Single(gateway.Upstream.To("fcm.googleapis.com"));
        Assert.Equal(new Uri($"https://fcm.googleapis.com/v1/projects/{GatewayHarness.FirebaseProject}/messages:send"), send.Uri);
        Assert.Equal($"Bearer {FakeUpstream.AccessToken}", send.Header("authorization"));
        Assert.Equal("application/json", send.ContentType);

        var message = send.Json().GetProperty("message");
        Assert.Equal(GatewayHarness.FcmDeviceToken, message.GetProperty("token").GetString());
        Assert.False(message.TryGetProperty("notification", out _)); // data-only
        Assert.Equal("HIGH", message.GetProperty("android").GetProperty("priority").GetString());

        var data = message.GetProperty("data");
        Assert.Equal(Payload, data.GetProperty("rd").GetString());
        Assert.Equal("message", data.GetProperty("kind").GetString());
        Assert.Equal("chan-7", data.GetProperty("collapse_id").GetString());
        Assert.Equal(3, data.EnumerateObject().Count());
    }

    [Fact]
    public async Task The_fcm_access_token_is_cached_until_shortly_before_it_expires()
    {
        await using var gateway = await GatewayHarness.StartAsync();
        var token = await gateway.RegisterFcmAsync();

        (await gateway.PushAsync(token, Payload, kind: "clear")).Dispose();
        gateway.Clock.Now += TimeSpan.FromMinutes(50);
        (await gateway.PushAsync(token, Payload)).Dispose();
        Assert.Single(gateway.Upstream.To("oauth2.googleapis.com"));

        gateway.Clock.Now += TimeSpan.FromMinutes(5); // 55 minutes: within five of the hour
        (await gateway.PushAsync(token, Payload)).Dispose();
        Assert.Equal(2, gateway.Upstream.To("oauth2.googleapis.com").Count);

        Assert.Equal("clear", gateway.Upstream.To("fcm.googleapis.com")[0].Json()
            .GetProperty("message").GetProperty("data").GetProperty("kind").GetString());
    }

    // ── Upstream answers → gateway status ────────────────────────────────────

    [Theory]
    [InlineData(400, """{"reason":"BadDeviceToken"}""", 410)]
    [InlineData(410, """{"reason":"Unregistered","timestamp":1700000000000}""", 410)]
    [InlineData(410, """{"reason":"ExpiredToken"}""", 410)]
    [InlineData(400, """{"reason":"DeviceTokenNotForTopic"}""", 502)] // a wrong bundle id must not wipe every device
    [InlineData(403, """{"reason":"InvalidProviderToken"}""", 502)]
    [InlineData(429, """{"reason":"TooManyRequests"}""", 502)]
    [InlineData(500, """{"reason":"InternalServerError"}""", 502)]
    [InlineData(503, "not json", 502)]
    public async Task Apns_answers_map_to_gateway_statuses(int upstream, string body, int expected)
    {
        await using var gateway = await GatewayHarness.StartAsync();
        var token = await gateway.RegisterApnsAsync();
        gateway.Upstream.Respond = _ => FakeUpstream.Answer((HttpStatusCode)upstream, body);

        using var response = await gateway.PushAsync(token, Payload);

        Assert.Equal(expected, (int)response.StatusCode);
        Assert.Equal(expected == 410 ? "unregistered" : "upstream_failed", await GatewayHarness.ErrorOf(response));
    }

    [Theory]
    [InlineData(404, """{"error":{"code":404,"message":"Requested entity was not found.","status":"NOT_FOUND","details":[{"@type":"type.googleapis.com/google.firebase.fcm.v1.FcmError","errorCode":"UNREGISTERED"}]}}""", 410)]
    [InlineData(400, """{"error":{"code":400,"message":"The registration token is not a valid FCM registration token","status":"INVALID_ARGUMENT","details":[{"@type":"type.googleapis.com/google.firebase.fcm.v1.FcmError","errorCode":"INVALID_ARGUMENT"},{"@type":"type.googleapis.com/google.rpc.BadRequest","fieldViolations":[{"field":"message.token","description":"Invalid registration token"}]}]}}""", 410)]
    [InlineData(400, """{"error":{"code":400,"message":"Invalid value at 'message.data'","status":"INVALID_ARGUMENT","details":[{"@type":"type.googleapis.com/google.rpc.BadRequest","fieldViolations":[{"field":"message.data[0].value","description":"Invalid value"}]}]}}""", 502)]
    [InlineData(403, """{"error":{"code":403,"message":"SenderId mismatch","status":"PERMISSION_DENIED","details":[{"@type":"type.googleapis.com/google.firebase.fcm.v1.FcmError","errorCode":"SENDER_ID_MISMATCH"}]}}""", 502)]
    [InlineData(429, """{"error":{"code":429,"status":"RESOURCE_EXHAUSTED","details":[{"@type":"type.googleapis.com/google.firebase.fcm.v1.FcmError","errorCode":"QUOTA_EXCEEDED"}]}}""", 502)]
    [InlineData(503, """{"error":{"code":503,"status":"UNAVAILABLE"}}""", 502)]
    [InlineData(500, "<html>oops</html>", 502)]
    public async Task Fcm_answers_map_to_gateway_statuses(int upstream, string body, int expected)
    {
        await using var gateway = await GatewayHarness.StartAsync();
        var token = await gateway.RegisterFcmAsync();
        gateway.Upstream.Respond = request => request.Uri.Host == "fcm.googleapis.com"
            ? FakeUpstream.Answer((HttpStatusCode)upstream, body)
            : FakeUpstream.Default(request);

        using var response = await gateway.PushAsync(token, Payload);

        Assert.Equal(expected, (int)response.StatusCode);
    }

    [Fact]
    public async Task A_refused_service_account_or_an_unreachable_upstream_is_502()
    {
        await using var gateway = await GatewayHarness.StartAsync();
        var fcm = await gateway.RegisterFcmAsync();
        var apns = await gateway.RegisterApnsAsync();

        gateway.Upstream.Respond = request => request.Uri.Host == "oauth2.googleapis.com"
            ? FakeUpstream.Answer(HttpStatusCode.BadRequest, """{"error":"invalid_grant"}""")
            : FakeUpstream.Default(request);
        using (var response = await gateway.PushAsync(fcm, Payload))
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);

        gateway.Upstream.Respond = request =>
            throw new HttpRequestException(HttpRequestError.ConnectionError, $"could not reach {request.Uri}");
        using (var response = await gateway.PushAsync(apns, Payload))
            Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
    }

    [Fact]
    public async Task A_401_from_fcm_drops_the_cached_access_token()
    {
        await using var gateway = await GatewayHarness.StartAsync();
        var token = await gateway.RegisterFcmAsync();

        gateway.Upstream.Respond = request => request.Uri.Host == "fcm.googleapis.com"
            ? FakeUpstream.Answer(HttpStatusCode.Unauthorized, """{"error":{"code":401,"status":"UNAUTHENTICATED"}}""")
            : FakeUpstream.Default(request);
        (await gateway.PushAsync(token, Payload)).Dispose();

        gateway.Upstream.Respond = FakeUpstream.Default;
        using var response = await gateway.PushAsync(token, Payload);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, gateway.Upstream.To("oauth2.googleapis.com").Count);
    }

    // ── Push validation ──────────────────────────────────────────────────────

    [Fact]
    public async Task A_payload_of_2048_bytes_is_forwarded_and_one_more_is_413()
    {
        await using var gateway = await GatewayHarness.StartAsync();
        var token = await gateway.RegisterApnsAsync();

        using (var atLimit = await gateway.PushAsync(token, Convert.ToBase64String(new byte[2048])))
            Assert.Equal(HttpStatusCode.OK, atLimit.StatusCode);

        using (var over = await gateway.PushAsync(token, Convert.ToBase64String(new byte[2049])))
        {
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, over.StatusCode);
            Assert.Equal("payload_too_large", await GatewayHarness.ErrorOf(over));
        }

        using (var far = await gateway.PushAsync(token, Convert.ToBase64String(new byte[10_000])))
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, far.StatusCode);

        Assert.Single(gateway.Upstream.Requests);
    }

    [Fact]
    public async Task A_request_body_over_16_kib_is_413()
    {
        await using var gateway = await GatewayHarness.StartAsync();
        var token = await gateway.RegisterApnsAsync();
        var padded = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["gateway_token"] = token, ["payload"] = Payload, ["kind"] = "message",
            ["padding"] = new string('x', GatewayEndpoints.MaximumBodyBytes)
        });

        using var response = await gateway.Client.PostAsync("/v1/push", new StringContent(padded, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal("request_too_large", await GatewayHarness.ErrorOf(response));
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Theory]
    [InlineData("not base64!!", "message", "c", 400, "invalid_payload")]
    [InlineData("", "message", "c", 400, "invalid_payload")]
    [InlineData("AAAA", "silent", "c", 400, "invalid_kind")]
    [InlineData("AAAA", "message", "has space", 400, "invalid_collapse_id")]
    [InlineData("AAAA", "message", "0123456789012345678901234567890123456789012345678901234567890123456789", 400, "invalid_collapse_id")]
    public async Task Bad_pushes_are_refused_before_anything_is_sent(string payload, string kind, string collapseId, int status, string error)
    {
        await using var gateway = await GatewayHarness.StartAsync();
        var token = await gateway.RegisterApnsAsync();

        using var response = await gateway.PushAsync(token, payload, collapseId, kind);

        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal(error, await GatewayHarness.ErrorOf(response));
        Assert.Empty(gateway.Upstream.Requests);
    }

    [Fact]
    public async Task A_tampered_or_foreign_gateway_token_is_refused()
    {
        await using var gateway = await GatewayHarness.StartAsync();
        var token = await gateway.RegisterApnsAsync();
        var tampered = token[..^2] + (token[^2] == 'A' ? 'B' : 'A') + token[^1];
        var foreign = new GatewayTokenSealer(RandomNumberGenerator.GetBytes(32))
            .Seal(new DeviceTarget(PushPlatform.Apns, GatewayHarness.BundleId, GatewayHarness.ApnsDeviceToken));

        foreach (var bad in new[] { tampered, foreign, "garbage" })
        {
            using var response = await gateway.PushAsync(bad, Payload);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("invalid_gateway_token", await GatewayHarness.ErrorOf(response));
        }

        Assert.Empty(gateway.Upstream.Requests);
    }

    // ── Rate limits ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Pushes_are_limited_per_device_however_many_tokens_it_holds()
    {
        await using var gateway = await GatewayHarness.StartAsync(options =>
            options.RateLimits.PushPerTokenPerMinute = 2);

        var first = await gateway.RegisterApnsAsync();
        var second = await gateway.RegisterApnsAsync(); // same device, fresh token
        var other = await gateway.RegisterFcmAsync();

        using (var one = await gateway.PushAsync(first, Payload))
            Assert.Equal(HttpStatusCode.OK, one.StatusCode);
        using (var two = await gateway.PushAsync(second, Payload))
            Assert.Equal(HttpStatusCode.OK, two.StatusCode);

        using (var three = await gateway.PushAsync(first, Payload))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, three.StatusCode);
            Assert.Equal("rate_limited", await GatewayHarness.ErrorOf(three));
            Assert.Equal(TimeSpan.FromSeconds(10), three.Headers.RetryAfter?.Delta);
        }

        using (var elsewhere = await gateway.PushAsync(other, Payload))
            Assert.Equal(HttpStatusCode.OK, elsewhere.StatusCode);

        Assert.Equal(2, gateway.Upstream.To("api.sandbox.push.apple.com").Count);
    }

    [Fact]
    public async Task Registrations_are_limited_per_source_address()
    {
        await using var gateway = await GatewayHarness.StartAsync(options =>
            options.RateLimits.RegisterPerIpPerMinute = 3);

        var first = IPAddress.Parse("203.0.113.7");
        var second = IPAddress.Parse("198.51.100.20");

        for (var attempt = 0; attempt < 3; attempt++)
            Assert.Equal(200, await RegisterFromAsync(gateway.Server, first));

        Assert.Equal(429, await RegisterFromAsync(gateway.Server, first));
        Assert.Equal(200, await RegisterFromAsync(gateway.Server, second));

        // The middleware's own refusal has the gateway's error shape and says when to come back.
        for (var attempt = 0; attempt < 3; attempt++)
            (await gateway.PostRegisterAsync("apns", GatewayHarness.ApnsDeviceToken, GatewayHarness.BundleId)).Dispose();

        using var last = await gateway.PostRegisterAsync("apns", GatewayHarness.ApnsDeviceToken, GatewayHarness.BundleId);
        Assert.Equal(HttpStatusCode.TooManyRequests, last.StatusCode);
        Assert.Equal("rate_limited", await GatewayHarness.ErrorOf(last));
        Assert.Equal(TimeSpan.FromSeconds(10), last.Headers.RetryAfter?.Delta);
    }

    [Fact]
    public async Task Pushes_are_limited_per_source_address()
    {
        await using var gateway = await GatewayHarness.StartAsync(options =>
            options.RateLimits.PushPerIpPerMinute = 2);
        var token = await gateway.RegisterApnsAsync();
        var server = IPAddress.Parse("2001:db8:1:2::10");
        var sameHost = IPAddress.Parse("2001:db8:1:2:ffff::99"); // the same /64
        var elsewhere = IPAddress.Parse("2001:db8:1:3::10");

        Assert.Equal(200, await PushFromAsync(gateway.Server, server, token));
        Assert.Equal(200, await PushFromAsync(gateway.Server, sameHost, token));
        Assert.Equal(429, await PushFromAsync(gateway.Server, server, token));
        Assert.Equal(200, await PushFromAsync(gateway.Server, elsewhere, token));
    }

    [Fact]
    public async Task A_trusted_proxy_forwards_the_callers_address()
    {
        await using var gateway = await GatewayHarness.StartAsync(options =>
        {
            options.RateLimits.RegisterPerIpPerMinute = 1;
            options.TrustedProxies = ["10.0.0.0/8"];
        });
        var proxy = IPAddress.Parse("10.1.2.3");

        Assert.Equal(200, await RegisterFromAsync(gateway.Server, proxy, forwardedFor: "203.0.113.7"));
        Assert.Equal(200, await RegisterFromAsync(gateway.Server, proxy, forwardedFor: "198.51.100.20"));
        Assert.Equal(429, await RegisterFromAsync(gateway.Server, proxy, forwardedFor: "203.0.113.7"));
    }

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64")]
    public void Source_addresses_are_grouped(string address, string key) =>
        Assert.Equal(key, GatewayRateLimits.SourceKey(IPAddress.Parse(address)));

    // ── Logging ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task Nothing_logged_ever_holds_a_token_or_a_payload()
    {
        await using var gateway = await GatewayHarness.StartAsync();
        var apns = await gateway.RegisterApnsAsync();
        var fcm = await gateway.RegisterFcmAsync();

        gateway.Upstream.Respond = _ => FakeUpstream.Answer(HttpStatusCode.InternalServerError, """{"reason":"InternalServerError"}""");
        (await gateway.PushAsync(apns, Payload)).Dispose();
        (await gateway.PushAsync(fcm, Payload)).Dispose();

        gateway.Upstream.Respond = request =>
            throw new HttpRequestException(HttpRequestError.ConnectionError, $"could not reach {request.Uri}");
        (await gateway.PushAsync(apns, Payload)).Dispose();
        (await gateway.PushAsync(fcm, Payload)).Dispose();

        var logged = string.Join("\n", gateway.Logs.Lines);
        Assert.Contains("APNs", logged); // the failures were logged, just not their secrets
        Assert.Contains("FCM", logged);

        foreach (var secret in new[]
                 {
                     GatewayHarness.ApnsDeviceToken, GatewayHarness.FcmDeviceToken, apns, fcm, Payload,
                     FakeUpstream.AccessToken
                 })
            Assert.DoesNotContain(secret, logged, StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<int> RegisterFromAsync(TestServer server, IPAddress address, string? forwardedFor = null)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string>
        {
            ["platform"] = "apns", ["platform_token"] = GatewayHarness.ApnsDeviceToken, ["app_id"] = GatewayHarness.BundleId
        });
        return await SendFromAsync(server, address, "/v1/register", body, forwardedFor);
    }

    private static async Task<int> PushFromAsync(TestServer server, IPAddress address, string token)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string>
        {
            ["gateway_token"] = token, ["payload"] = Payload, ["kind"] = "message"
        });
        return await SendFromAsync(server, address, "/v1/push", body, null);
    }

    private static async Task<int> SendFromAsync(TestServer server, IPAddress address, string path, byte[] body, string? forwardedFor)
    {
        var context = await server.SendAsync(http =>
        {
            http.Request.Method = HttpMethods.Post;
            http.Request.Path = path;
            http.Request.ContentType = "application/json";
            http.Request.ContentLength = body.Length;
            http.Request.Body = new MemoryStream(body);
            http.Connection.RemoteIpAddress = address;

            if (forwardedFor is not null)
                http.Request.Headers["X-Forwarded-For"] = forwardedFor;
        });

        return context.Response.StatusCode;
    }
}
