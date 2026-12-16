using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using RaindropServer.Security;
using RaindropServer.Users;

namespace RaindropServer.E2ee;

/// <param name="Nonce">32 random bytes for a device key to sign, usable once.</param>
/// <param name="ExpiresAtUtc">When the challenge lapses.</param>
public sealed record AuthChallengeResponse(byte[] Nonce, DateTime ExpiresAtUtc);

/// <param name="UserId">The account to sign in to.</param>
/// <param name="DeviceId">The device signing in.</param>
/// <param name="Nonce">The nonce <see cref="DeviceAuthService.BeginAsync"/> issued for that account.</param>
/// <param name="Signature">The device key's signature over <see cref="DeviceAuthService.SignedBytes"/>.</param>
/// <param name="Certificate">The device's certificate; needed until the device is registered here.</param>
/// <param name="Username">The username to claim; needed when the UUID has no account yet.</param>
/// <param name="AuthenticatorCode">An authenticator or backup code; needed when the device is new to an account that has an authenticator.</param>
/// <param name="ClaimCode">A claim code from the server's owner (<see cref="AccountClaimService"/>): the device's new identity takes the account over.</param>
/// <param name="IdentityReplacement">The recovery words' approval for the device's new identity to take the old one's place.</param>
public sealed record CompleteAuthRequest(
    Guid UserId, Guid DeviceId, byte[] Nonce, byte[] Signature, byte[]? Certificate, string? Username,
    string? AuthenticatorCode = null, string? ClaimCode = null, string? InviteCode = null,
    IdentityReplacementProof? IdentityReplacement = null);

/// <param name="UserId">The account the device wants to join.</param>
/// <param name="DeviceId">The device asking.</param>
/// <param name="Nonce">A nonce <see cref="DeviceAuthService.BeginAsync"/> issued for that account.</param>
/// <param name="Signature">The device key's signature over <see cref="DeviceAuthService.SignedBytes"/>.</param>
/// <param name="Certificate">The device's certificate, signed by the account's identity key.</param>
public sealed record RequestRecoveryRequest(
    Guid UserId, Guid DeviceId, byte[] Nonce, byte[] Signature, byte[]? Certificate);

/// <summary>
/// Signing in. There are no passwords: an account belongs to whoever holds a device key that the account's
/// identity key has certified, so a session is opened by a device signing a one-time challenge, and
/// is bound to that device from the start.
/// </summary>
/// <remarks>
/// <para>
/// One call covers the three things a device can be to this server. A device already registered signs
/// in with its signature alone. A device the account has not seen presents its certificate, which
/// must be signed by the account's identity key — only somebody holding the owner's identity can
/// make one. And a UUID with no account registers: the certificate establishes the identity key and
/// the username is claimed in the same step.
/// </para>
/// <para>
/// The signed bytes include this server's own identity key, so a challenge relayed here from another
/// server (or from here to another) yields a signature that is of no use. Every refusal that would
/// tell a caller whether a UUID or device exists is the same <c>invalid_credentials</c>.
/// </para>
/// <para>
/// A device new to an account that has an authenticator also has to present a code from it (see
/// <see cref="AccountSecurityService"/>). A device already registered never does, and neither does
/// the first device of a new account.
/// </para>
/// </remarks>
public sealed class DeviceAuthService
{
    private static readonly byte[] Context = "raindrop/auth/v1\n"u8.ToArray();
    private const int NonceBytes = 32;

    /// <summary>
    /// Challenges are handed to anybody who asks, so how many may be outstanding is bounded: beyond
    /// this, new ones are refused until some lapse rather than letting an anonymous caller grow the
    /// table without limit.
    /// </summary>
    private const int MaximumOutstandingChallenges = 20_000;

    private readonly IUserStore _users;
    private readonly IDeviceStore _devices;
    private readonly UserService _accounts;
    private readonly DeviceService _deviceService;
    private readonly AccountSecurityService _security;
    private readonly AccountClaimService _claims;
    private readonly IIdentityReplacementStore _replacements;
    private readonly AccountGate _gate;
    private readonly ServerIdentity _identity;
    private readonly E2eeOptions _options;
    private readonly TimeProvider _time;

    private readonly ConcurrentDictionary<string, (Guid UserId, DateTime ExpiresAtUtc)> _challenges =
        new(StringComparer.Ordinal);

    public DeviceAuthService(
        IUserStore users,
        IDeviceStore devices,
        UserService accounts,
        DeviceService deviceService,
        AccountSecurityService security,
        AccountClaimService claims,
        IIdentityReplacementStore replacements,
        AccountGate gate,
        ServerIdentity identity,
        E2eeOptions options,
        TimeProvider? time = null)
    {
        _claims = claims;
        _replacements = replacements;
        _gate = gate;
        _users = users;
        _devices = devices;
        _accounts = accounts;
        _deviceService = deviceService;
        _security = security;
        _identity = identity;
        _options = options;
        _time = time ?? TimeProvider.System;
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    /// <summary>
    /// The exact bytes a device signs: the context, this server's identity key length-prefixed, then
    /// the nonce. Mirrors <c>Session::sign_auth_challenge</c> in the Rust core.
    /// </summary>
    public static byte[] SignedBytes(ReadOnlySpan<byte> serverIdentityKey, ReadOnlySpan<byte> nonce)
    {
        var bytes = new byte[Context.Length + 2 + serverIdentityKey.Length + nonce.Length];
        Context.CopyTo(bytes, 0);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(Context.Length), checked((ushort)serverIdentityKey.Length));
        serverIdentityKey.CopyTo(bytes.AsSpan(Context.Length + 2));
        nonce.CopyTo(bytes.AsSpan(Context.Length + 2 + serverIdentityKey.Length));
        return bytes;
    }

    /// <summary>Issues a one-time nonce for one of <paramref name="userId"/>'s devices to sign.</summary>
    public Task<AuthChallengeResponse> BeginAsync(Guid userId, CancellationToken cancellationToken)
    {
        if (userId == Guid.Empty)
            throw ApiException.BadRequest("invalid_user_id", "A non-empty UUID is required.");
        RequireIdentityKey();

        var now = UtcNow;
        if (_challenges.Count >= MaximumOutstandingChallenges)
        {
            foreach (var (key, challenge) in _challenges)
            {
                if (challenge.ExpiresAtUtc <= now)
                    _challenges.TryRemove(key, out _);
            }

            if (_challenges.Count >= MaximumOutstandingChallenges)
                throw ApiException.ServiceUnavailable("auth_busy", "Too many sign-ins are in progress. Try again shortly.");
        }

        // The same answer whether or not the UUID has an account: asking must not reveal who is here.
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var expires = now + _options.ChallengeLifetime;
        _challenges[Convert.ToHexString(nonce)] = (userId, expires);
        return Task.FromResult(new AuthChallengeResponse(nonce, expires));
    }

    /// <summary>
    /// Opens a session for a device that signed its challenge. The challenge is used up whether or not
    /// the signature is good.
    /// </summary>
    public Task<SessionResponse> CompleteAsync(CompleteAuthRequest request, CancellationToken cancellationToken) =>
        _gate.RunAsync(request.UserId, () => CompleteInGateAsync(request, cancellationToken), cancellationToken);

    private async Task<SessionResponse> CompleteInGateAsync(CompleteAuthRequest request, CancellationToken cancellationToken)
    {
        if (request is { ClaimCode: not null, IdentityReplacement: not null })
            throw ApiException.BadRequest("invalid_replacement",
                "An account is either claimed with the owner's code or has its identity replaced, not both.");

        var proof = await ProveAsync(
            request.UserId, request.DeviceId, request.Nonce, request.Signature, request.Certificate, cancellationToken);
        var user = proof.User;

        if (request.ClaimCode is not null)
            return await ReclaimAsync(request, proof, cancellationToken);
        if (request.IdentityReplacement is { } replacement)
            return await ReplaceIdentityAsync(request, replacement, proof, cancellationToken);

        // From here on the caller holds the device key. What is left is whether that device is the
        // account owner's, which the certificate's signer answers.
        if (user is null || user.Status == UserStatus.Erased)
        {
            if (proof.Registered)
                throw Refused();

            // An erased account's id comes back only with the identity that held it: its identity key is
            // kept for exactly this. Anybody else's certificate made out to that id is refused before an
            // account is written, so its authorship and anything left of it cannot be taken over.
            if (await _devices.FindIdentityAsync(request.UserId, cancellationToken) is { } kept
                && !CryptographicOperations.FixedTimeEquals(kept.IdentityKey, proof.Presented!.UserIdentityKey))
                throw Refused();

            user = await _accounts.RegisterForDeviceAsync(
                request.UserId, request.Username, cancellationToken, request.InviteCode);
            await _deviceService.RegisterCertificateAsync(user.UserId, request.Certificate, cancellationToken);
        }
        else
        {
            // A removal in force is refused before anything is added to the account, a new device included.
            if (user.Status == UserStatus.Removed)
                await _accounts.CheckReturningAsync(user.UserId, cancellationToken);

            if (!proof.Registered)
            {
                await RequireAccountIdentityAsync(user, proof.Presented!, cancellationToken);
                await _security.RequireCodeForNewDeviceAsync(
                    user.UserId, request.DeviceId, proof.SignatureKey, request.AuthenticatorCode, cancellationToken);
                await _deviceService.RegisterCertificateAsync(user.UserId, request.Certificate, cancellationToken);
            }

            user = await _accounts.RejoinForDeviceAsync(user, cancellationToken);
        }

        return await _accounts.OpenDeviceSessionAsync(user, request.DeviceId, cancellationToken);
    }

    /// <summary>
    /// Starts the wait after which a device new to an account is let in without an authenticator code
    /// (see <see cref="AccountSecurityService.StartRecoveryAsync"/>), or answers with the one already
    /// running. Proven exactly like <see cref="CompleteAsync"/>: a fresh challenge signed by the device,
    /// and its certificate from the account's identity key.
    /// </summary>
    public async Task<PendingRecovery> RequestRecoveryAsync(RequestRecoveryRequest request, CancellationToken cancellationToken)
    {
        var proof = await ProveAsync(
            request.UserId, request.DeviceId, request.Nonce, request.Signature, request.Certificate, cancellationToken);

        if (proof.User is not { Status: UserStatus.Active or UserStatus.LeftDataPreserved } user)
            throw Refused();
        if (proof.Registered)
            throw ApiException.Conflict("recovery_not_needed", "This device is already on the account: it can simply sign in.");

        await RequireAccountIdentityAsync(user, proof.Presented!, cancellationToken);
        return await _security.StartRecoveryAsync(user.UserId, request.DeviceId, proof.SignatureKey, cancellationToken);
    }

    /// <summary>
    /// A new identity takes an account over with a claim code from the server's owner: the account's
    /// old identity is reset — its devices revoked and their sessions ended, its vault, authenticator
    /// and recovery waits dropped, every member told — and the presenting device's certificate becomes
    /// the account's identity. The code is spent before anything changes, so it works once.
    /// </summary>
    private async Task<SessionResponse> ReclaimAsync(
        CompleteAuthRequest request, Proof proof, CancellationToken cancellationToken)
    {
        if (proof.User is not { Status: UserStatus.Active or UserStatus.LeftDataPreserved } user
            || proof.Registered
            || !_claims.TryRedeem(user.UserId, request.ClaimCode))
        {
            throw ApiException.Unauthorized("invalid_claim",
                "That claim code is not right for this account, was already used, or has lapsed. Ask the " +
                "server's owner for a new one.");
        }

        // The code is spent: from here the reset has to finish whether or not the caller stays
        // connected, or the old identity's sessions could outlive a hang-up. They end first.
        _deviceService.EndAllSessions(user.UserId);
        var finish = CancellationToken.None;
        await _deviceService.ResetIdentityForClaimAsync(user.UserId, finish);
        await _deviceService.RegisterCertificateAsync(
            user.UserId, request.Certificate, finish, IdentityResetReason.Claimed);
        user = await _accounts.RejoinForDeviceAsync(user, finish);
        return await _accounts.OpenDeviceSessionAsync(user, request.DeviceId, finish);
    }

    /// <summary>
    /// A person's new identity takes the old one's place, approved by their recovery words and, when the
    /// account has an authenticator, a code from it. The account keeps its id, username, roles and
    /// authorship. The signature is checked before the code, so only somebody with the words gets to try
    /// one, and every refusal before that point is the same.
    /// </summary>
    private async Task<SessionResponse> ReplaceIdentityAsync(
        CompleteAuthRequest request, IdentityReplacementProof replacement, Proof proof, CancellationToken cancellationToken)
    {
        if (proof.User is not { Status: UserStatus.Active or UserStatus.LeftDataPreserved } user
            || proof.Registered
            || !replacement.Next.IsWellFormed
            || await _devices.FindIdentityAsync(user.UserId, cancellationToken) is not { } identity
            || CryptographicOperations.FixedTimeEquals(identity.IdentityKey, proof.Presented!.UserIdentityKey)
            || await _replacements.FindAuthorityAsync(user.UserId, cancellationToken) is not { } current
            || !Ed25519Signatures.Verify(current.Authority.PublicKey,
                replacement.Next.ReplacementBytes(RequireIdentityKey(), user.UserId, request.Nonce, request.Certificate!),
                replacement.Signature))
        {
            throw ReplacementRefused();
        }

        // Everything that could refuse comes before the swap: after it, the old identity is gone.
        if (user.Status != UserStatus.Active)
            await _accounts.CheckReturningAsync(user.UserId, cancellationToken);
        await _security.RequireCodeForReplacementAsync(user.UserId, request.AuthenticatorCode, cancellationToken);

        var now = UtcNow;
        var replaced = await _devices.ListDevicesAsync([user.UserId], includeRevoked: false, cancellationToken);
        var device = new DeviceRecord(
            user.UserId, request.DeviceId, proof.SignatureKey, request.Certificate!, now, RevokedAtUtc: null);

        // The commit and everything after it ignore the caller's token: a cancelled or lost answer
        // must not leave a committed swap with the old identity's sessions still open.
        bool swapped;
        try
        {
            swapped = await _replacements.TrySwapAsync(
                new IdentitySwap(
                    new UserIdentityRecord(user.UserId, proof.Presented.UserIdentityKey, now, now, IdentityResetReason.RecoveryWords),
                    device, current.Authority.PublicKey, new RecoveryAuthorityRecord(user.UserId, replacement.Next, now)),
                CancellationToken.None);
        }
        catch
        {
            // The commit may have landed before the failure: end every session, then report it.
            _deviceService.EndAllSessions(user.UserId);
            throw;
        }

        if (!swapped)
            throw ReplacementRefused();

        await _deviceService.AfterReplacedAsync(replaced, device);
        user = await _accounts.RejoinForDeviceAsync(user, CancellationToken.None);
        return await _accounts.OpenDeviceSessionAsync(user, request.DeviceId, CancellationToken.None);
    }

    private static ApiException ReplacementRefused() =>
        ApiException.Unauthorized("invalid_replacement",
            "The identity could not be replaced. Check that the recovery words are the ones for this account.");

    /// <summary>What a signed challenge established about its caller.</summary>
    /// <param name="User">The account, if there is one.</param>
    /// <param name="Registered">Whether the device is already active on it.</param>
    /// <param name="Presented">The certificate the device presented, when it is not registered.</param>
    /// <param name="SignatureKey">The device key that signed.</param>
    private sealed record Proof(UserRecord? User, bool Registered, DeviceCertificate? Presented, byte[] SignatureKey);

    /// <summary>
    /// Uses up the challenge and checks that the device signed it: with its registered key, or with the
    /// key in a certificate about exactly this user and device. Every failure is the same refusal.
    /// </summary>
    private async Task<Proof> ProveAsync(
        Guid userId, Guid deviceId, byte[]? nonce, byte[]? signature, byte[]? certificateBytes,
        CancellationToken cancellationToken)
    {
        var serverKey = RequireIdentityKey();

        if (nonce is not { Length: NonceBytes }
            || !_challenges.TryRemove(Convert.ToHexString(nonce), out var challenge)
            || challenge.UserId != userId
            || challenge.ExpiresAtUtc <= UtcNow)
        {
            throw ApiException.Unauthorized("invalid_challenge", "Ask for a challenge first; it lapses after a short while.");
        }

        var user = await _users.FindByIdAsync(userId, cancellationToken);
        var device = await _devices.FindDeviceAsync(userId, deviceId, cancellationToken);
        var registered = device is { IsActive: true };

        // Which key must have signed: the registered device's, or the one in a certificate that is
        // about exactly this user and device. A revoked device is not helped by presenting its
        // certificate again — registering it is refused, because its id is taken.
        byte[] signatureKey;
        DeviceCertificate? presented = null;
        if (registered)
        {
            signatureKey = device!.SignatureKey;
        }
        else
        {
            if (certificateBytes is null)
                throw Refused();

            var certificate = DeviceCertificate.Parse(certificateBytes);
            if (certificate.UserId != userId || certificate.DeviceId != deviceId || !certificate.IsSignatureValid())
                throw Refused();

            presented = certificate;
            signatureKey = certificate.DeviceSignatureKey;
        }

        if (!Ed25519Signatures.Verify(signatureKey, SignedBytes(serverKey, nonce), signature ?? []))
            throw Refused();

        return new Proof(user, registered, presented, signatureKey);
    }

    /// <summary>
    /// Refuses a certificate not signed by <paramref name="user"/>'s identity key. Checked before the
    /// authenticator, so that only somebody holding that key ever gets to try a code — or to learn
    /// there is one to try.
    /// </summary>
    private async Task RequireAccountIdentityAsync(
        UserRecord user, DeviceCertificate presented, CancellationToken cancellationToken)
    {
        // An account with no identity key has never had a device (one made with a password, by an
        // older build). Letting a certificate establish its identity here would hand the account to
        // whoever asked first; its owner gets it back with a claim code.
        var identity = await _devices.FindIdentityAsync(user.UserId, cancellationToken);
        if (identity is null)
            throw Refused();

        if (!CryptographicOperations.FixedTimeEquals(identity.IdentityKey, presented.UserIdentityKey))
            throw ApiException.Conflict("identity_mismatch",
                "That certificate was signed by a different identity key than this account's.");
    }

    private byte[] RequireIdentityKey() =>
        _identity.IdentityKey
        ?? throw ApiException.ServiceUnavailable("auth_unavailable",
            "This server has no identity key, so devices cannot sign in to it.");

    private static ApiException Refused() =>
        ApiException.Unauthorized("invalid_credentials", "This device could not be signed in to that account.");
}
