using RaindropServer.Configuration;
using RaindropServer.Grpc;
using RaindropServer.Security;

namespace RaindropServer.Tests;

public class RateLimitTests
{
    private static (AccountRateLimiter Limiter, AuthClock Clock) Limiter(Action<RateLimitOptions>? configure = null)
    {
        var options = new RateLimitOptions { Messages = new RateLimit(burst: 3, perMinute: 6) };
        configure?.Invoke(options);
        var clock = new AuthClock();
        return (new AccountRateLimiter(options, clock), clock);
    }

    [Fact]
    public void A_burst_is_allowed_then_calls_come_back_at_the_refill_rate()
    {
        var (limiter, clock) = Limiter();
        var member = Guid.NewGuid();

        for (var call = 0; call < 3; call++)
            limiter.Acquire(member, RateLimitOptions.MessagesPolicy);

        var refused = Assert.Throws<ApiException>(() => limiter.Acquire(member, RateLimitOptions.MessagesPolicy));
        Assert.Equal("rate_limited", refused.Code);
        Assert.Equal(TimeSpan.FromSeconds(10), refused.RetryAfter);

        // Six a minute: one more every ten seconds, and no more than that.
        clock.Now += TimeSpan.FromSeconds(10);
        limiter.Acquire(member, RateLimitOptions.MessagesPolicy);
        Assert.Throws<ApiException>(() => limiter.Acquire(member, RateLimitOptions.MessagesPolicy));

        // A long pause refills only up to the burst.
        clock.Now += TimeSpan.FromHours(1);
        for (var call = 0; call < 3; call++)
            limiter.Acquire(member, RateLimitOptions.MessagesPolicy);
        Assert.Throws<ApiException>(() => limiter.Acquire(member, RateLimitOptions.MessagesPolicy));
    }

    [Fact]
    public void Accounts_and_classes_of_call_have_allowances_of_their_own()
    {
        var (limiter, _) = Limiter();
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();

        for (var call = 0; call < 3; call++)
            limiter.Acquire(alice, RateLimitOptions.MessagesPolicy);
        Assert.Throws<ApiException>(() => limiter.Acquire(alice, RateLimitOptions.MessagesPolicy));

        limiter.Acquire(bob, RateLimitOptions.MessagesPolicy);
        limiter.Acquire(alice, RateLimitOptions.DefaultPolicy);
        limiter.Acquire(alice, RateLimitOptions.ChangesPolicy);
    }

    [Fact]
    public void Switched_off_or_unlimited_classes_never_refuse()
    {
        var (off, _) = Limiter(options => options.Enabled = false);
        var (unlimited, _) = Limiter(options => options.Messages = new RateLimit(burst: 1, perMinute: 0));
        var member = Guid.NewGuid();

        for (var call = 0; call < 100; call++)
        {
            off.Acquire(member, RateLimitOptions.MessagesPolicy);
            unlimited.Acquire(member, RateLimitOptions.MessagesPolicy);
        }
    }

    [Fact]
    public void Buckets_left_alone_until_they_are_full_are_forgotten()
    {
        var (limiter, clock) = Limiter();
        for (var member = 0; member < 50; member++)
            limiter.Acquire(Guid.NewGuid(), RateLimitOptions.MessagesPolicy);
        Assert.Equal(50, limiter.TrackedBuckets);

        clock.Now += TimeSpan.FromMinutes(6);
        limiter.Acquire(Guid.NewGuid(), RateLimitOptions.MessagesPolicy);

        Assert.Equal(1, limiter.TrackedBuckets);
    }

    [Fact]
    public void Calls_are_filed_under_their_class_and_anything_else_is_default()
    {
        Assert.Equal(RateLimitOptions.MessagesPolicy, RateLimitPolicies.For("/raindrop.v1.TextChannelService/SendEncryptedMessage"));
        Assert.Equal(RateLimitOptions.UploadsPolicy, RateLimitPolicies.For("/raindrop.v1.AttachmentService/Upload"));
        Assert.Equal(RateLimitOptions.ChangesPolicy, RateLimitPolicies.For("/raindrop.v1.ChannelService/CreateChannel"));
        Assert.Equal(RateLimitOptions.DefaultPolicy, RateLimitPolicies.For("/raindrop.v1.TextChannelService/GetHistory"));
    }

    [Fact]
    public void Limits_that_cannot_work_are_errors_and_tight_ones_warnings()
    {
        var report = new ConfigurationReport();
        new RateLimitOptions
        {
            Messages = new RateLimit(burst: 0, perMinute: 60),
            Uploads = new RateLimit(burst: 5, perMinute: -1),
            Changes = new RateLimit(burst: 1, perMinute: 1)
        }.Validate(report.Section("rateLimits"));

        Assert.Contains(report.Problems, p => p.Severity == ConfigurationSeverity.Error && p.Setting.EndsWith("messages.burst", StringComparison.Ordinal));
        Assert.Contains(report.Problems, p => p.Severity == ConfigurationSeverity.Error && p.Setting.EndsWith("uploads.perMinute", StringComparison.Ordinal));
        Assert.Contains(report.Problems, p => p.Severity == ConfigurationSeverity.Warning && p.Setting.EndsWith("changes.perMinute", StringComparison.Ordinal));
    }
}
