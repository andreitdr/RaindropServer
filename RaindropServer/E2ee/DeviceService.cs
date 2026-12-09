using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using RaindropServer.Events;
using RaindropServer.Security;
using RaindropServer.Users;

namespace RaindropServer.E2ee;

/// <summary>
/// Every rule about end-to-end encryption identities on this server: which identity key a user has,
/// which devices belong to them, and which session runs on which device.
/// </summary>
/// <remarks>
/// The server holds public keys and opaque blobs only; it can never sign as a user or read what they
/// encrypt. What it enforces is access, the part it has to be trusted with anyway:
/// <list type="bullet">
/// <item>A device is accepted only with a certificate its user's identity key signed. The first
/// device a user registers establishes that key.</item>
/// <item>A session is opened by a device signing in (<see cref="DeviceAuthService"/>), bound to it
/// from the start. What changes the account's devices still checks that it is bound, as defence in
/// depth, and a device is only ever added by signing in, where the authenticator is asked for.</item>
/// <item>Clients check every certificate and identity key themselves against what they pinned; the
/// server's checks are defence in depth, not the guarantee.</item>
/// </list>
/// </remarks>
public sealed class DeviceService
{
    private static readonly byte[] BindingContext = "raindrop/session-binding/v1\n"u8.ToArray();
    private const int NonceBytes = 32;

    private readonly IDeviceStore _devices;
    private readonly IUserStore _users;
    private readonly ISessionStore _sessions;
    private readonly IEventPublisher _events;
    private readonly IReadOnlyList<IDeviceListener> _deviceListeners;
    private readonly IReadOnlyList<ISessionListener> _sessionListeners;
    private readonly E2eeOptions _options;
    private readonly TimeProvider _time;

    // Outstanding challenges, keyed by the session token they were issued to.
    private readonly ConcurrentDictionary<string, (byte[] Nonce, DateTime ExpiresAtUtc)> _challenges =
        new(StringComparer.Ordinal);

    public DeviceService(
        IDeviceStore devices,
        IUserStore users,
        ISessionStore sessions,
        IEventPublisher events,
        E2eeOptions options,
        IEnumerable<IDeviceListener>? deviceListeners = null,
        IEnumerable<ISessionListener>? sessionListeners = null,
        TimeProvider? time = null)
    {
        _devices = devices;
        _users = users;
        _sessions = sessions;
        _events = events;
        _options = options;
        _deviceListeners = deviceListeners?.ToList() ?? [];
        _sessionListeners = sessionListeners?.ToList() ?? [];
        _time = time ?? TimeProvider.System;
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    // ── Devices ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Confirms the device the session is bound to, from its certificate: a no-op that clients make on
    /// connecting, because it answers <c>device_exists</c> for a device that was revoked. It adds no
    /// device. A device new to the account comes in by signing in (<see cref="DeviceAuthService"/>), the
    /// one place the authenticator is asked for, so a session cannot be used to add one without it.
    /// </summary>
    public async Task<DeviceSummary> RegisterDeviceAsync(
        UserSession session, RegisterDeviceRequest request, CancellationToken cancellationToken)
    {
        await RequireActiveAsync(session, cancellationToken);
        RequireBound(session);
        if (DeviceCertificate.Parse(request.Certificate).DeviceId != session.DeviceId)
            throw ApiException.Forbidden("certificate_mismatch",
                "That certificate is for another device. A new device is added by signing in with it.");

        return ToSummary(await RegisterCertificateAsync(session.UserId, request.Certificate, cancellationToken));
    }

    /// <summary>
    /// The rule behind <see cref="RegisterDeviceAsync"/>, for a caller that has already established
    /// who <paramref name="userId"/> is — a session, or <see cref="DeviceAuthService"/> signing a
    /// device in. The certificate must be about that user and signed by their identity key; when they
    /// have none yet this device establishes it.
    /// </summary>
    public async Task<DeviceRecord> RegisterCertificateAsync(
        Guid userId, byte[]? certificateBytes, CancellationToken cancellationToken)
    {
        var certificate = DeviceCertificate.Parse(certificateBytes);
        if (certificate.UserId != userId)
            throw ApiException.Forbidden("certificate_mismatch", "That certificate is for a different user.");
        if (!certificate.IsSignatureValid())
            throw ApiException.BadRequest("invalid_certificate", "The certificate's signature does not verify.");

        var now = UtcNow;
        var identity = await _devices.FindIdentityAsync(userId, cancellationToken);
        if (identity is null)
        {
            await _devices.TryCreateIdentityAsync(
                new UserIdentityRecord(userId, certificate.UserIdentityKey, now), cancellationToken);
            identity = await _devices.FindIdentityAsync(userId, cancellationToken);
        }

        if (identity is null || !CryptographicOperations.FixedTimeEquals(identity.IdentityKey, certificate.UserIdentityKey))
            throw ApiException.Conflict("identity_mismatch",
                "That certificate was signed by a different identity key than this account's. Sign in with " +
                "the identity this account belongs to.");

        if (await _devices.FindDeviceAsync(userId, certificate.DeviceId, cancellationToken) is { } existing)
        {
            if (existing.IsActive && existing.Certificate.AsSpan().SequenceEqual(certificateBytes))
                return existing;

            throw ApiException.Conflict("device_exists", "This account already has a device with that id.");
        }

        var active = await _devices.ListDevicesAsync([userId], includeRevoked: false, cancellationToken);
        if (active.Count >= _options.MaximumDevicesPerUser)
            throw ApiException.Conflict("too_many_devices",
                $"An account may have at most {_options.MaximumDevicesPerUser} devices. Revoke one first.");

        var device = new DeviceRecord(
            userId, certificate.DeviceId, certificate.DeviceSignatureKey, certificateBytes!, now, null);

        if (!await _devices.AddDeviceAsync(device, cancellationToken))
            throw ApiException.Conflict("device_exists", "This account already has a device with that id.");

        await NotifyAsync(listener => listener.OnDeviceAddedAsync(device, cancellationToken));
        await _events.PublishAsync(E2eeEventTypes.DeviceAdded,
            new DeviceEvent(device.UserId, device.DeviceId, device.Certificate));

        return device;
    }

    /// <summary>The identity keys and active devices of the given users: what a client needs to check them.</summary>
    public async Task<ListDevicesResponse> ListDevicesAsync(
        UserSession session, ListDevicesRequest request, CancellationToken cancellationToken)
    {
        await RequireActiveAsync(session, cancellationToken);

        var userIds = (request.UserIds ?? []).Where(id => id != Guid.Empty).Distinct().ToList();
        if (userIds.Count > _options.MaximumUsersPerListing)
            throw ApiException.BadRequest("too_many_users",
                $"Ask about at most {_options.MaximumUsersPerListing} users at once.");

        var identities = (await _devices.FindIdentitiesAsync(userIds, cancellationToken))
            .ToDictionary(identity => identity.UserId);
        var devices = (await _devices.ListDevicesAsync(userIds, includeRevoked: false, cancellationToken))
            .ToLookup(device => device.UserId);

        return new ListDevicesResponse(userIds
            .Select(id => new UserDevices(
                id,
                identities.GetValueOrDefault(id)?.IdentityKey,
                devices[id].Select(ToSummary).ToList()))
            .ToList());
    }

    /// <summary>
    /// Revokes one of the caller's devices and ends its sessions. Needs a session bound to a device,
    /// unless the device being revoked is the caller's own.
    /// </summary>
    public async Task<MessageResponse> RevokeDeviceAsync(
        UserSession session, RevokeDeviceRequest request, CancellationToken cancellationToken)
    {
        await RequireActiveAsync(session, cancellationToken);
        if (session.DeviceId != request.DeviceId)
            RequireBound(session);

        var device = await _devices.FindDeviceAsync(session.UserId, request.DeviceId, cancellationToken);
        if (device is null || !device.IsActive)
            throw ApiException.NotFound("device_not_found", "No active device of yours has that id.");

        var now = UtcNow;
        if (!await _devices.RevokeDeviceAsync(session.UserId, request.DeviceId, now, cancellationToken))
            throw ApiException.NotFound("device_not_found", "No active device of yours has that id.");

        await AfterRevokedAsync(device with { RevokedAtUtc = now }, cancellationToken);
        return new MessageResponse("The device was revoked.");
    }

    /// <summary>
    /// Resets <paramref name="userId"/>'s identity for a new one taking the account over with a claim
    /// code from the server's owner (<see cref="AccountClaimService"/>): every device is revoked and the
    /// identity key forgotten, so the new identity's certificate establishes its own, and every member is told.
    /// </summary>
    public async Task ResetIdentityForClaimAsync(Guid userId, CancellationToken cancellationToken)
    {
        await EraseAsync(userId, cancellationToken);
        await _events.PublishAsync(E2eeEventTypes.IdentityReset, new IdentityResetEvent(userId));
    }

    /// <summary>
    /// Forgets what end-to-end encryption held for a user: their devices and the sessions bound to them,
    /// and — unless <paramref name="keepIdentityKey"/> — their identity key. Used when an account is claimed
    /// by a new identity, and when one is erased, which keeps the key: an erased account's id may only come
    /// back with the identity it belonged to (<see cref="DeviceAuthService.CompleteAsync"/>), never with
    /// somebody else's.
    /// </summary>
    public async Task EraseAsync(Guid userId, CancellationToken cancellationToken, bool keepIdentityKey = false)
    {
        var devices = await _devices.ListDevicesAsync([userId], includeRevoked: false, cancellationToken);
        var now = UtcNow;

        await _devices.RevokeAllDevicesAsync(userId, now, cancellationToken);
        if (!keepIdentityKey)
            await _devices.DeleteIdentityAsync(userId, cancellationToken);

        foreach (var device in devices)
            await AfterRevokedAsync(device with { RevokedAtUtc = now }, cancellationToken);

        await NotifyAsync(listener => listener.OnIdentityResetAsync(userId, cancellationToken));
    }

    private async Task AfterRevokedAsync(DeviceRecord device, CancellationToken cancellationToken)
    {
        _sessions.RemoveAllForDevice(device.UserId, device.DeviceId);
        foreach (var listener in _sessionListeners)
        {
            try
            {
                await listener.OnSessionsChangedAsync(device.UserId, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine($"[raindrop] {listener.GetType().Name} failed for member {device.UserId}: {ex.Message}");
            }
        }

        await NotifyAsync(listener => listener.OnDeviceRevokedAsync(device, cancellationToken));
        await _events.PublishAsync(E2eeEventTypes.DeviceRevoked,
            new DeviceEvent(device.UserId, device.DeviceId, device.Certificate));
    }

    // ── Binding a session to a device ────────────────────────────────────────

    /// <summary>Issues a one-time nonce for this session to sign with a device key.</summary>
    public async Task<SessionChallengeResponse> CreateChallengeAsync(UserSession session, CancellationToken cancellationToken)
    {
        await RequireActiveAsync(session, cancellationToken);

        var now = UtcNow;
        foreach (var (token, challenge) in _challenges)
        {
            if (challenge.ExpiresAtUtc <= now)
                _challenges.TryRemove(token, out _);
        }

        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var expires = now + _options.ChallengeLifetime;
        _challenges[session.Token] = (nonce, expires);
        return new SessionChallengeResponse(nonce, expires);
    }

    /// <summary>
    /// Binds the session to one of its user's active devices, given that device's signature over the
    /// session's outstanding challenge. The challenge is used up whether or not the signature is good.
    /// </summary>
    public async Task<MessageResponse> BindSessionAsync(
        UserSession session, BindSessionRequest request, CancellationToken cancellationToken)
    {
        await RequireActiveAsync(session, cancellationToken);

        if (!_challenges.TryRemove(session.Token, out var challenge) || challenge.ExpiresAtUtc <= UtcNow)
            throw ApiException.BadRequest("no_challenge", "Ask for a challenge first; it lapses after a short while.");

        var device = await _devices.FindDeviceAsync(session.UserId, request.DeviceId, cancellationToken);
        if (device is null || !device.IsActive)
            throw ApiException.NotFound("device_not_found", "No active device of yours has that id.");

        var signed = BindingContext.Concat(challenge.Nonce).ToArray();
        if (!Ed25519Signatures.Verify(device.SignatureKey, signed, request.Signature ?? []))
            throw ApiException.Unauthorized("invalid_signature", "The signature does not match that device's key.");

        if (!_sessions.BindDevice(session.Token, device.DeviceId))
            throw ApiException.Unauthorized("invalid_session", "The session token is invalid or has expired. Log in again.");

        return new MessageResponse("This session is bound to the device.");
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static void RequireBound(UserSession session)
    {
        if (session.DeviceId is null)
            throw ApiException.Forbidden("device_required",
                "This needs a session bound to one of your devices. Sign in from a device that has your keys.");
    }

    private async Task<UserRecord> RequireActiveAsync(UserSession session, CancellationToken cancellationToken)
    {
        var user = await _users.FindByIdAsync(session.UserId, cancellationToken);
        if (user is null || user.Status != UserStatus.Active)
            throw ApiException.Unauthorized("invalid_session", "This account is no longer a member of the server.");
        return user;
    }

    private async Task NotifyAsync(Func<IDeviceListener, Task> call)
    {
        foreach (var listener in _deviceListeners)
        {
            try
            {
                await call(listener);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine($"[raindrop] {listener.GetType().Name} failed: {ex.Message}");
            }
        }
    }

    private static DeviceSummary ToSummary(DeviceRecord device) =>
        new(device.DeviceId, device.Certificate, device.CreatedAtUtc);
}

/// <summary>
/// Revokes an erased member's devices and drops what was kept for them. Their public identity key stays,
/// so their id can come back only with their own identity. A member who left but preserved their data
/// keeps everything for a possible return.
/// </summary>
internal sealed class ErasedMemberCleanup : IErasureListener
{
    private readonly DeviceService _devices;

    public ErasedMemberCleanup(DeviceService devices) => _devices = devices;

    public Task OnErasedAsync(Guid userId, CancellationToken cancellationToken) =>
        _devices.EraseAsync(userId, cancellationToken, keepIdentityKey: true);
}
