using System.Net;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PushGateway.Apns;
using PushGateway.Fcm;
using PushGateway.Tokens;

namespace PushGateway;

/// <summary>Builds the gateway's web application: what <c>Program</c> runs and what the tests host in memory.</summary>
public static class GatewayApp
{
    /// <summary>How long one upstream request may take before the push counts as failed.</summary>
    public static readonly TimeSpan UpstreamTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Registers everything on <paramref name="builder"/>, builds it, and maps the endpoints.
    /// <paramref name="overrides"/> runs last, so a test can swap the upstream handlers or the clock.
    /// </summary>
    /// <exception cref="InvalidOperationException">The options are invalid, or a key file cannot be read.</exception>
    public static WebApplication Build(WebApplicationBuilder builder, GatewayOptions options, Action<IServiceCollection>? overrides = null)
    {
        options.Validate();

        var services = builder.Services;
        services.AddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton(new GatewayTokenSealer(options.SecretBytes()));
        services.AddSingleton<GatewayRateLimits>();
        GatewayRateLimits.AddTo(services, options);

        if (options.Apns.IsConfigured)
        {
            // HTTP/2 only, as APNs requires; several connections so a busy gateway is not held to one
            // connection's stream limit. No logging handlers: their lines carry the request URI, and an
            // APNs URI ends in the device token.
            services.AddHttpClient(ApnsSender.ClientName, client =>
                {
                    client.Timeout = UpstreamTimeout;
                    client.DefaultRequestVersion = HttpVersion.Version20;
                    client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact;
                })
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    EnableMultipleHttp2Connections = true,
                    PooledConnectionLifetime = TimeSpan.FromMinutes(30)
                })
                .RemoveAllLoggers();
            services.AddSingleton<IPushProvider>(provider => new ApnsSender(
                options.Apns,
                provider.GetRequiredService<IHttpClientFactory>(),
                provider.GetRequiredService<TimeProvider>(),
                provider.GetRequiredService<ILogger<ApnsSender>>()));
        }

        if (options.Fcm.IsConfigured)
        {
            services.AddHttpClient(FcmSender.ClientName, client => client.Timeout = UpstreamTimeout)
                .RemoveAllLoggers();
            services.AddSingleton<IPushProvider>(provider => new FcmSender(
                options.Fcm,
                provider.GetRequiredService<IHttpClientFactory>(),
                provider.GetRequiredService<TimeProvider>(),
                provider.GetRequiredService<ILogger<FcmSender>>()));
        }

        if (options.TrustedProxies.Length > 0)
            services.Configure<ForwardedHeadersOptions>(forwarded =>
            {
                forwarded.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
                forwarded.KnownProxies.Clear();
                forwarded.KnownIPNetworks.Clear();

                foreach (var proxy in options.TrustedProxies)
                    if (IPAddress.TryParse(proxy, out var address))
                        forwarded.KnownProxies.Add(address);
                    else
                        forwarded.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(proxy));
            });

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = GatewayEndpoints.MaximumBodyBytes;
        });

        overrides?.Invoke(services);

        var app = builder.Build();

        // Read the key files now, so a bad one stops the gateway at start rather than at its first push.
        _ = app.Services.GetServices<IPushProvider>().ToList();

        foreach (var warning in options.Warnings)
            app.Logger.LogWarning("{Warning}", warning);

        if (options.TrustedProxies.Length > 0)
            app.UseForwardedHeaders();

        app.UseRateLimiter();
        GatewayEndpoints.Map(app);

        return app;
    }
}
