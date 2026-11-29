using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;

namespace PushGateway;

/// <summary>
/// The gateway's rate limits, all sliding one-minute windows with no queue: per source address on
/// both endpoints (ASP.NET Core's rate-limiting middleware), and per device on <c>/v1/push</c>.
/// </summary>
/// <remarks>
/// The per-device limit cannot be a middleware policy: the gateway token is in the JSON body, which
/// the middleware runs before. So the push handler asks <see cref="TryAcquireDevice"/> once it has
/// opened the token, and the partition is a hash of the device itself rather than of the token's
/// text — re-registering for a fresh gateway token does not buy a fresh allowance.
/// </remarks>
public sealed class GatewayRateLimits : IDisposable
{
    /// <summary>The middleware policy on <c>/v1/register</c>.</summary>
    public const string RegisterPolicy = "register";

    /// <summary>The middleware policy on <c>/v1/push</c>.</summary>
    public const string PushPolicy = "push";

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private const int Segments = 6;

    /// <summary>
    /// What <c>Retry-After</c> says when the limiter gives no figure (a sliding window never does): one
    /// segment, the soonest any permit comes back.
    /// </summary>
    internal static readonly TimeSpan SegmentLength = Window / Segments;

    private readonly PartitionedRateLimiter<string> _devices;

    public GatewayRateLimits(GatewayOptions options)
    {
        var limit = options.RateLimits.PushPerTokenPerMinute;
        _devices = PartitionedRateLimiter.Create<string, string>(key =>
            RateLimitPartition.GetSlidingWindowLimiter(key, _ => Sliding(limit)));
    }

    /// <summary>Takes one push from <paramref name="target"/>'s allowance, or says how long until there is one.</summary>
    public bool TryAcquireDevice(DeviceTarget target, out TimeSpan retryAfter)
    {
        using var lease = _devices.AttemptAcquire(DeviceKey(target));
        retryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? wait : SegmentLength;
        return lease.IsAcquired;
    }

    /// <summary>A device's partition: a hash, so the limiter's keys hold no token.</summary>
    internal static string DeviceKey(DeviceTarget target) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{(byte)target.Platform}\n{target.AppId}\n{target.Token}")));

    /// <summary>Registers both per-address policies and the 429 answer.</summary>
    public static void AddTo(IServiceCollection services, GatewayOptions options)
    {
        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.OnRejected = (context, cancellationToken) =>
            {
                SetRetryAfter(context.HttpContext.Response,
                    context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? wait : SegmentLength);

                return new ValueTask(GatewayEndpoints.Error(StatusCodes.Status429TooManyRequests, "rate_limited")
                    .ExecuteAsync(context.HttpContext));
            };

            limiter.AddPolicy(RegisterPolicy, http => RateLimitPartition.GetSlidingWindowLimiter(
                SourceKey(http.Connection.RemoteIpAddress), _ => Sliding(options.RateLimits.RegisterPerIpPerMinute)));
            limiter.AddPolicy(PushPolicy, http => RateLimitPartition.GetSlidingWindowLimiter(
                SourceKey(http.Connection.RemoteIpAddress), _ => Sliding(options.RateLimits.PushPerIpPerMinute)));
        });
    }

    /// <summary>
    /// The caller's partition: an IPv4 address as itself, an IPv6 address by its /64 — one host
    /// usually holds a whole /64, and counting each of its addresses apart would make the limit
    /// meaningless.
    /// </summary>
    internal static string SourceKey(IPAddress? address)
    {
        if (address is null)
            return "unknown";

        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (address.AddressFamily != AddressFamily.InterNetworkV6)
            return address.ToString();

        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return $"{new IPAddress(bytes)}/64";
    }

    /// <summary>Writes <c>Retry-After</c> in whole seconds, rounded up.</summary>
    internal static void SetRetryAfter(HttpResponse response, TimeSpan wait) =>
        response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);

    private static SlidingWindowRateLimiterOptions Sliding(int permits) => new()
    {
        PermitLimit = permits,
        Window = Window,
        SegmentsPerWindow = Segments,
        QueueLimit = 0,
        AutoReplenishment = true
    };

    /// <inheritdoc />
    public void Dispose() => _devices.Dispose();
}
