using RaindropServer.Configuration;

namespace RaindropServer.Security;

/// <summary>
/// One class of calls' allowance per account: <see cref="Burst"/> calls at once, refilled at
/// <see cref="PerMinute"/> a minute. A <see cref="PerMinute"/> of 0 lifts the limit for the class.
/// </summary>
public sealed class RateLimit
{
    public RateLimit()
    {
    }

    public RateLimit(int burst, int perMinute)
    {
        Burst = burst;
        PerMinute = perMinute;
    }

    /// <summary>How many calls a member may make in a row before they have to wait.</summary>
    public int Burst { get; set; }

    /// <summary>How many calls a minute the allowance refills by; 0 for no limit.</summary>
    public int PerMinute { get; set; }

    /// <summary>Whether this class is limited at all.</summary>
    public bool IsLimited => PerMinute > 0;
}

/// <summary>
/// How often one signed-in account may call the server (<see cref="AccountRateLimiter"/>). Every device
/// of an account shares one allowance, per class of call. The defaults are far above what a person
/// does, so only a runaway client or a member flooding the server ever meets them.
/// </summary>
public sealed class RateLimitOptions
{
    /// <summary>The policy names the transport files calls under.</summary>
    public const string MessagesPolicy = "messages";
    public const string UploadsPolicy = "uploads";
    public const string ChangesPolicy = "changes";
    public const string DefaultPolicy = "default";

    /// <summary>Whether signed-in calls are limited at all. Calls made before signing in are always limited.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Sending, deleting and reporting messages.</summary>
    public RateLimit Messages { get; set; } = new(burst: 30, perMinute: 120);

    /// <summary>Starting and streaming file uploads; a resumed upload costs one more.</summary>
    public RateLimit Uploads { get; set; } = new(burst: 20, perMinute: 60);

    /// <summary>
    /// Changes to the server and to the account: channels, roles, invites, removing members, a new
    /// username or password.
    /// </summary>
    public RateLimit Changes { get; set; } = new(burst: 15, perMinute: 30);

    /// <summary>Every other signed-in call — reads, presence, read markers — as a guard against floods.</summary>
    public RateLimit Default { get; set; } = new(burst: 300, perMinute: 1200);

    /// <summary>The allowance for <paramref name="policy"/>; an unknown name gets <see cref="Default"/>.</summary>
    public RateLimit For(string policy) => policy switch
    {
        MessagesPolicy => Messages,
        UploadsPolicy => Uploads,
        ChangesPolicy => Changes,
        _ => Default
    };

    /// <summary>Reports limits that cannot work, and ones low enough to get in members' way.</summary>
    public void Validate(ConfigurationReport report)
    {
        Check(report, MessagesPolicy, Messages, quietBelow: 10);
        Check(report, UploadsPolicy, Uploads, quietBelow: 5);
        Check(report, ChangesPolicy, Changes, quietBelow: 3);
        Check(report, DefaultPolicy, Default, quietBelow: 60);
    }

    private static void Check(ConfigurationReport report, string name, RateLimit limit, int quietBelow)
    {
        if (limit.PerMinute < 0)
            report.Error($"{name}.perMinute", "cannot be negative; 0 lifts the limit.");

        if (!limit.IsLimited)
            return;

        if (limit.Burst < 1)
            report.Error($"{name}.burst", $"is {limit.Burst}, so no call of this kind could ever be made; it must be at least 1.");

        if (limit.PerMinute < quietBelow)
            report.Warn($"{name}.perMinute",
                $"is {limit.PerMinute}, low enough that members doing ordinary things may be told to wait.");
    }
}
