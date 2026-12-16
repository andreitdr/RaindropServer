namespace RaindropServer.E2ee;

// Byte arrays travel as protobuf `bytes`; the gRPC layer (RaindropServer.Grpc) maps these records.

// ── Devices and identity keys ────────────────────────────────────────────────

/// <param name="Certificate">The device certificate, signed by the user's identity key.</param>
public record RegisterDeviceRequest(byte[] Certificate);

/// <param name="UserIds">Whose identity keys and devices to fetch. At most 500.</param>
public record ListDevicesRequest(IReadOnlyList<Guid> UserIds);

/// <param name="DeviceId">The device to revoke; one of the caller's own.</param>
public record RevokeDeviceRequest(Guid DeviceId);

/// <param name="DeviceId">The device, one of the caller's own.</param>
/// <param name="Certificate">Its certificate, exactly as uploaded; clients verify it themselves.</param>
/// <param name="CreatedAtUtc">When it was registered.</param>
public record DeviceSummary(Guid DeviceId, byte[] Certificate, DateTime CreatedAtUtc);

/// <param name="UserId">The user.</param>
/// <param name="IdentityKey">Their public identity key, or null before their first device is registered.</param>
/// <param name="Devices">Their active devices, oldest first.</param>
/// <param name="ResetAtUtc">When that key took another's place; null for an account's first.</param>
/// <param name="ResetReason">Why it did.</param>
public record UserDevices(
    Guid UserId, byte[]? IdentityKey, IReadOnlyList<DeviceSummary> Devices,
    DateTime? ResetAtUtc = null, IdentityResetReason ResetReason = IdentityResetReason.Unknown);

public record ListDevicesResponse(IReadOnlyList<UserDevices> Users);

// ── Binding a session to a device ────────────────────────────────────────────

/// <param name="Nonce">32 random bytes to sign, valid for <see cref="ExpiresAtUtc"/>, usable once.</param>
public record SessionChallengeResponse(byte[] Nonce, DateTime ExpiresAtUtc);

/// <param name="DeviceId">The device this session runs on.</param>
/// <param name="Signature">
/// The device signature key's Ed25519 signature over <c>"raindrop/session-binding/v1\n" ‖ nonce</c>.
/// </param>
public record BindSessionRequest(Guid DeviceId, byte[] Signature);

// ── Events ───────────────────────────────────────────────────────────────────

/// <summary>Event types, open strings like every other event name.</summary>
public static class E2eeEventTypes
{
    /// <summary>A user registered a device. Data: <see cref="DeviceEvent"/>.</summary>
    public const string DeviceAdded = "e2ee.device.added";

    /// <summary>A device was revoked. Data: <see cref="DeviceEvent"/>.</summary>
    public const string DeviceRevoked = "e2ee.device.revoked";

    /// <summary>
    /// A user replaced their identity key, revoking every device. Clients show that user's safety
    /// number as changed. Data: <see cref="IdentityResetEvent"/>.
    /// </summary>
    public const string IdentityReset = "e2ee.identity.reset";

    /// <summary>
    /// A wait to let a device in without an authenticator code started, was cancelled or ended. To the
    /// account only: its devices warn the person, who cancels it if it was not them. Data:
    /// <see cref="RecoveryChangedEvent"/>.
    /// </summary>
    public const string RecoveryChanged = "e2ee.recovery.changed";
}

/// <param name="UserId">Whose device.</param>
/// <param name="DeviceId">Which device.</param>
/// <param name="Certificate">Its certificate.</param>
public record DeviceEvent(Guid UserId, Guid DeviceId, byte[] Certificate);

/// <param name="UserId">The user whose identity key was reset.</param>
/// <param name="Reason">Why.</param>
public record IdentityResetEvent(Guid UserId, IdentityResetReason Reason);

/// <summary>A device waiting to be let in without an authenticator code.</summary>
/// <param name="DeviceId">The device.</param>
/// <param name="RequestedAtUtc">When it started waiting.</param>
/// <param name="EligibleAtUtc">When it gets in, unless cancelled before then.</param>
public sealed record PendingRecovery(Guid DeviceId, DateTime RequestedAtUtc, DateTime EligibleAtUtc);

/// <param name="Recoveries">Every wait still running on the account, oldest first.</param>
public sealed record RecoveryChangedEvent(IReadOnlyList<PendingRecovery> Recoveries);
