namespace RaindropServer.E2ee;

/// <summary>
/// Server code that reacts when devices come and go. The MLS delivery service uses it to take a
/// revoked device out of every group, and a plugin can use it for auditing. Called by
/// <see cref="DeviceService"/> after the change is written. A listener that throws is reported and
/// stepped over, because the change has already happened.
/// </summary>
public interface IDeviceListener
{
    Task OnDeviceAddedAsync(DeviceRecord device, CancellationToken cancellationToken) => Task.CompletedTask;

    Task OnDeviceRevokedAsync(DeviceRecord device, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>The user's identity key is gone and every device of theirs revoked.</summary>
    Task OnIdentityResetAsync(Guid userId, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// The user's account was erased: every device of theirs is revoked, but the identity key is kept, so
    /// the id can come back only with the identity that held it. By default, the same as a reset; a
    /// listener that keeps something for that identity's return overrides it.
    /// </summary>
    Task OnErasedAsync(Guid userId, CancellationToken cancellationToken) =>
        OnIdentityResetAsync(userId, cancellationToken);

    /// <summary>
    /// The user put a new identity in the old one's place (<see cref="DeviceAuthService"/>). The new one is
    /// already stored. By default, the same as a reset.
    /// </summary>
    Task OnIdentityReplacedAsync(Guid userId, CancellationToken cancellationToken) =>
        OnIdentityResetAsync(userId, cancellationToken);
}

/// <summary>End-to-end encryption limits.</summary>
public sealed class E2eeOptions
{
    /// <summary>The most active devices one user may have.</summary>
    public int MaximumDevicesPerUser { get; set; } = 10;

    /// <summary>How long a session-binding challenge may be answered.</summary>
    public TimeSpan ChallengeLifetime { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How long a pairing waits for one of the person's devices to approve it.</summary>
    public TimeSpan PairingLifetime { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The largest sealed identity vault accepted.</summary>
    public int MaximumVaultBytes { get; set; } = 256 * 1024;

    /// <summary>The largest pairing approval accepted; it carries the vault's contents to the new device.</summary>
    public int MaximumPairingApprovalBytes { get; set; } = 512 * 1024;

    /// <summary>How many pairings may be open at once. They are opened anonymously, so this bounds the memory they can hold.</summary>
    public int MaximumOpenPairings { get; set; } = 1000;

    /// <summary>
    /// How many anonymous sign-in, recovery and pairing calls one address may make each minute.
    /// Zero switches the limit off.
    /// </summary>
    public int AnonymousRequestsPerMinute { get; set; } = 60;

    /// <summary>Wrong authenticator codes an account may be given within <see cref="AuthenticatorLockout"/> before it is locked for the rest of it.</summary>
    public int MaximumAuthenticatorFailures { get; set; } = 5;

    public TimeSpan AuthenticatorLockout { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How long a device that holds the account's identity key — recovered with the recovery words —
    /// waits to be let in without an authenticator code, while the account's devices are told and may
    /// cancel. <see cref="TimeSpan.Zero"/> lets nobody in without a code.
    /// </summary>
    public TimeSpan RecoveryWait { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    /// How many devices may be waiting on one account at once. Each needs the identity key, so this
    /// only bounds somebody who has the recovery words already.
    /// </summary>
    public int MaximumPendingRecoveries { get; set; } = 5;

    /// <summary>
    /// How long an authenticator the account changed still approves replacing its identity, and nothing
    /// else: a stolen device can change it, and this is how long its owner has to notice.
    /// </summary>
    public TimeSpan DisplacedAuthenticatorLifetime { get; set; } = TimeSpan.FromDays(30);

    /// <summary>How long a claim code the server's owner issued (<see cref="AccountClaimService"/>) works.</summary>
    public TimeSpan ClaimLifetime { get; set; } = TimeSpan.FromHours(24);

    /// <summary>The most users one device listing may ask about.</summary>
    public int MaximumUsersPerListing { get; set; } = 500;

    // ── The MLS delivery service ──

    /// <summary>The largest commit, Welcome, group info or key package accepted.</summary>
    public int MaximumMlsMessageBytes { get; set; } = 256 * 1024;

    /// <summary>How many one-time key packages one device may keep on the server.</summary>
    public int MaximumKeyPackagesPerDevice { get; set; } = 200;

    /// <summary>How many key packages one upload may carry.</summary>
    public int MaximumKeyPackagesPerUpload { get; set; } = 100;

    /// <summary>Below this many one-time key packages, a device's owner is told to upload more.</summary>
    public int KeyPackageLowWatermark { get; set; } = 10;

    /// <summary>The most devices one commit may welcome, or one claim may ask for.</summary>
    public int MaximumWelcomeRecipients { get; set; } = 100;

    /// <summary>
    /// How many epochs of commits a group's log keeps. A device further behind rejoins by external
    /// commit (and misses the messages in between, as forward-only history means it would anyway).
    /// </summary>
    public int MaximumLogEpochs { get; set; } = 1000;

    /// <summary>The most commits one sync returns; a device further behind asks again.</summary>
    public int SyncPageSize { get; set; } = 500;

    /// <summary>
    /// How long a member waits between resets of one channel's group (a channel manager does not).
    /// Resets are already one per generation and need a reported commit or group info of the current
    /// generation; this bounds what one account can make everybody else rejoin. Zero switches it off.
    /// </summary>
    public TimeSpan GroupResetCooldown { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long after a reset only the device that asked for it may create the new generation's group,
    /// so nobody else can race it to that group's first state.
    /// </summary>
    public TimeSpan GroupCreatorReservation { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a group info may lag behind the group's epoch before a member may report it as what
    /// it cannot join from. A committer publishes one right after its commit; this is the time it has.
    /// </summary>
    public TimeSpan GroupInfoGrace { get; set; } = TimeSpan.FromSeconds(30);
}
