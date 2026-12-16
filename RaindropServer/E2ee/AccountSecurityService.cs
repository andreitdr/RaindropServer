using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using RaindropServer.Events;
using RaindropServer.Security;
using RaindropServer.Users;

namespace RaindropServer.E2ee;

/// <param name="LookupId">32 lower-case hex characters the sealed root is fetched by before signing in.</param>
/// <param name="SealedRoot">The root secret sealed under the recovery key.</param>
/// <param name="Vault">The vault sealed under the root.</param>
public sealed record PutIdentityVaultRequest(string? LookupId, byte[]? SealedRoot, byte[]? Vault);

/// <summary>The caller's vault; every field null when they have none.</summary>
public sealed record IdentityVaultResponse(string? LookupId, byte[]? SealedRoot, byte[]? Vault, DateTime? UpdatedAtUtc);

/// <param name="Secret">The TOTP secret.</param>
/// <param name="Code">A current code from it.</param>
/// <param name="BackupCodes">One-time codes for when the authenticator is lost.</param>
public sealed record EnrollAuthenticatorRequest(byte[]? Secret, string? Code, IReadOnlyList<string>? BackupCodes);

public sealed record AuthenticatorStatusResponse(bool Enabled, int BackupCodesLeft);

public sealed record StartPairingResponse(string PairingId, string TakeToken, DateTime ExpiresAtUtc);

/// <param name="SealedRoot">The root secret, sealed under the recovery key.</param>
/// <param name="Vault">The vault, sealed under the root.</param>
public sealed record SealedRootResponse(byte[] SealedRoot, byte[] Vault);

/// <summary>
/// What surrounds signing in with a device key: the vault and sealed root a person recovers their
/// identity from, the authenticator that guards adding a device, and the relay a brand-new device is
/// paired through.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why an authenticator at all.</b> A device joins an account by presenting a certificate signed by
/// the account's identity key, and the recovery words are enough to derive that key. The authenticator
/// is the second thing a device new to the account has to show, so words that leak are not, alone, the
/// account. Its secret is never in the vault — the vault opens with the words — and reaches a paired
/// device only over the pairing channel, which is why pairing needs no code typed: the new device
/// computes one.
/// </para>
/// <para>
/// <b>Getting back in without it.</b> Changing the authenticator needs a session bound to a device
/// and nothing else, so any device still paired replaces a lost one. With no device left, a backup
/// code stands in for a code, once each. With no backup code either, a device that proves it holds the
/// identity key can ask to be let in after <see cref="E2eeOptions.RecoveryWait"/>: the account's
/// devices are told at once and any of them can cancel, so leaked words alone still get nobody in
/// while the owner has a device to say no with.
/// </para>
/// </remarks>
public sealed class AccountSecurityService : IDeviceListener
{
    private const int LookupIdLength = 32;
    private const int MaximumSealedRootBytes = 256;
    private const int MaximumOfferBytes = 1024;
    private const int MinimumSecretBytes = 20;
    private const int MaximumSecretBytes = 64;
    private const int MaximumBackupCodes = 10;
    private const int MaximumDisplaced = 5;

    private readonly IIdentityVaultStore _vaults;
    private readonly IAuthenticatorStore _authenticators;
    private readonly IRecoveryStore _recoveries;
    private readonly IIdentityReplacementStore _replacements;
    private readonly IDeviceStore _devices;
    private readonly AccountGate _gate;
    private readonly IUserStore _users;
    private readonly IPairingRelay _pairings;
    private readonly IEventPublisher _events;
    private readonly ServerIdentity _identity;
    private readonly E2eeOptions _options;
    private readonly TimeProvider _time;

    // Wrong codes per account, so six digits cannot be walked through by somebody who holds the
    // recovery words. In memory: a restart forgives, which costs an attacker a restart they cannot cause.
    private readonly ConcurrentDictionary<Guid, (int Failures, DateTime WindowStartedUtc)> _failures = new();

    // The same for replacing the identity, counted apart: a stolen device can get codes wrong when adding a
    // device, and must not be able to keep its owner locked out of replacing the identity by doing so.
    private readonly ConcurrentDictionary<Guid, (int Failures, DateTime WindowStartedUtc)> _replacementFailures = new();

    public AccountSecurityService(
        IIdentityVaultStore vaults,
        IAuthenticatorStore authenticators,
        IRecoveryStore recoveries,
        IIdentityReplacementStore replacements,
        IDeviceStore devices,
        AccountGate gate,
        IUserStore users,
        IPairingRelay pairings,
        IEventPublisher events,
        ServerIdentity identity,
        E2eeOptions options,
        TimeProvider? time = null)
    {
        _vaults = vaults;
        _authenticators = authenticators;
        _recoveries = recoveries;
        _replacements = replacements;
        _devices = devices;
        _gate = gate;
        _users = users;
        _pairings = pairings;
        _events = events;
        _identity = identity;
        _options = options;
        _time = time ?? TimeProvider.System;
    }

    private DateTime UtcNow => _time.GetUtcNow().UtcDateTime;

    // ── The vault ────────────────────────────────────────────────────────────

    /// <summary>Stores the caller's sealed root and vault. Needs a bound session.</summary>
    public async Task<DateTime> PutVaultAsync(
        UserSession session, PutIdentityVaultRequest request, CancellationToken cancellationToken)
    {
        await RequireBoundAsync(session, cancellationToken);

        if (!IsLookupId(request.LookupId))
            throw ApiException.BadRequest("invalid_vault", $"A lookup id is {LookupIdLength} lower-case hex characters.");
        if (request.SealedRoot is not { Length: > 0 and <= MaximumSealedRootBytes })
            throw ApiException.BadRequest("invalid_vault", $"A sealed root is 1 to {MaximumSealedRootBytes} bytes.");
        if (request.Vault is not { Length: > 0 } || request.Vault.Length > _options.MaximumVaultBytes)
            throw ApiException.BadRequest("invalid_vault", $"A vault is 1 to {_options.MaximumVaultBytes} bytes.");

        var record = new IdentityVaultRecord(session.UserId, request.LookupId!, request.SealedRoot, request.Vault, UtcNow);
        if (!await ChangeAsync(session, () => _vaults.PutAsync(record, cancellationToken), cancellationToken))
            throw ApiException.Conflict("invalid_vault", "That lookup id cannot be used. Make a new recovery key.");

        return record.UpdatedAtUtc;
    }

    /// <summary>The caller's sealed root and vault. Needs a bound session.</summary>
    public async Task<IdentityVaultResponse> GetVaultAsync(UserSession session, CancellationToken cancellationToken)
    {
        await RequireBoundAsync(session, cancellationToken);
        var vault = await _vaults.FindAsync(session.UserId, cancellationToken);
        return new IdentityVaultResponse(vault?.LookupId, vault?.SealedRoot, vault?.Vault, vault?.UpdatedAtUtc);
    }

    /// <summary>
    /// The sealed root stored under a lookup id, and the vault sealed under that root, for anybody who
    /// asks: the caller is a device with the recovery words and no account yet. The id is 128 bits
    /// derived from the recovery key, so it cannot be guessed; the root opens only with that key, and
    /// the vault only with the root. The vault comes too so the device learns every server at once.
    /// </summary>
    public async Task<SealedRootResponse> GetSealedRootAsync(string? lookupId, CancellationToken cancellationToken)
    {
        if (IsLookupId(lookupId)
            && await _vaults.FindByLookupAsync(lookupId!, cancellationToken) is { } vault
            && await _users.FindByIdAsync(vault.UserId, cancellationToken) is { Status: UserStatus.Active or UserStatus.LeftDataPreserved })
        {
            return new SealedRootResponse(vault.SealedRoot, vault.Vault);
        }

        throw ApiException.NotFound("vault_not_found", "Nothing is stored for those recovery words on this server.");
    }

    // ── The authenticator ────────────────────────────────────────────────────

    /// <summary>
    /// Sets or replaces the caller's authenticator. Needs a bound session and a current code from the
    /// new secret — not from the old one, so a device still paired can replace an authenticator that
    /// was lost.
    /// </summary>
    public async Task<MessageResponse> EnrollAuthenticatorAsync(
        UserSession session, EnrollAuthenticatorRequest request, CancellationToken cancellationToken)
    {
        await RequireBoundAsync(session, cancellationToken);

        if (request.Secret is not { Length: >= MinimumSecretBytes and <= MaximumSecretBytes })
            throw ApiException.BadRequest("invalid_authenticator",
                $"An authenticator secret is {MinimumSecretBytes} to {MaximumSecretBytes} bytes.");

        var codes = (request.BackupCodes ?? []).Select(NormalizeBackupCode).Distinct(StringComparer.Ordinal).ToList();
        if (codes.Count > MaximumBackupCodes || codes.Any(code => code.Length is < 8 or > 32))
            throw ApiException.BadRequest("invalid_authenticator",
                $"At most {MaximumBackupCodes} backup codes, each 8 to 32 letters and digits.");

        var now = UtcNow;
        if (Totp.MatchingStep(request.Secret, (request.Code ?? "").Trim(), now) is not { } step)
            throw ApiException.Unauthorized("invalid_authenticator_code",
                "That code does not match. Check the authenticator app and this device's clock.");

        // The step just proven is spent: the same code cannot then add a device.
        var enrolled = new AuthenticatorRecord(session.UserId, request.Secret,
            codes.Select(code => HashBackupCode(session.UserId, code)).ToList(), step, now);
        await ChangeAsync(session, async () =>
        {
            await KeepDisplacedAsync(session.UserId, cancellationToken);
            await _authenticators.PutAsync(enrolled, cancellationToken);
            return true;
        }, cancellationToken);
        _failures.TryRemove(session.UserId, out _);

        return new MessageResponse("New devices now need a code from your authenticator.");
    }

    /// <summary>Removes the caller's authenticator. Needs a bound session.</summary>
    public async Task<MessageResponse> DisableAuthenticatorAsync(UserSession session, CancellationToken cancellationToken)
    {
        await RequireBoundAsync(session, cancellationToken);
        await ChangeAsync(session, async () =>
        {
            await KeepDisplacedAsync(session.UserId, cancellationToken);
            await _authenticators.DeleteAsync(session.UserId, cancellationToken);
            return true;
        }, cancellationToken);
        _failures.TryRemove(session.UserId, out _);
        return new MessageResponse("The authenticator was removed.");
    }

    public async Task<AuthenticatorStatusResponse> GetAuthenticatorStatusAsync(
        UserSession session, CancellationToken cancellationToken)
    {
        await RequireActiveAsync(session, cancellationToken);
        var authenticator = await _authenticators.FindAsync(session.UserId, cancellationToken);
        return new AuthenticatorStatusResponse(authenticator is not null, authenticator?.BackupCodeHashes.Count ?? 0);
    }

    /// <summary>
    /// Checks the code a device new to <paramref name="userId"/>'s account presented. Returns without
    /// complaint when the account has no authenticator, or when the device presents no code but has
    /// waited out its recovery (<see cref="StartRecoveryAsync"/>) with the same key. Called by
    /// <see cref="DeviceAuthService"/> only after the device has shown a certificate signed by the
    /// account's identity key, so nobody else can learn from the answer whether an account has one.
    /// </summary>
    public async Task RequireCodeForNewDeviceAsync(
        Guid userId, Guid deviceId, byte[] signatureKey, string? code, CancellationToken cancellationToken)
    {
        var authenticator = await _authenticators.FindAsync(userId, cancellationToken);
        if (authenticator is null)
            return;

        code = (code ?? "").Trim();
        if (code.Length == 0)
        {
            if (await HasWaitedOutRecoveryAsync(userId, deviceId, signatureKey, cancellationToken))
                return;

            throw ApiException.Unauthorized("authenticator_required",
                "This account needs a code from your authenticator to add a device.");
        }

        var now = UtcNow;
        ThrowIfLocked(_failures, userId, now);

        if (await AcceptAsync(authenticator, code, now, cancellationToken))
        {
            _failures.TryRemove(userId, out _);
            return;
        }

        CountFailure(_failures, userId, now);
        throw ApiException.Unauthorized("invalid_authenticator_code", "That code is not right, or was already used.");
    }

    private void ThrowIfLocked(
        ConcurrentDictionary<Guid, (int Failures, DateTime WindowStartedUtc)> counts, Guid userId, DateTime now)
    {
        if (counts.TryGetValue(userId, out var failures)
            && now - failures.WindowStartedUtc < _options.AuthenticatorLockout
            && failures.Failures >= _options.MaximumAuthenticatorFailures)
        {
            throw ApiException.Unauthorized("authenticator_locked",
                "Too many wrong codes. Wait a while before trying again, or approve the device from one you already use.");
        }
    }

    private void CountFailure(
        ConcurrentDictionary<Guid, (int Failures, DateTime WindowStartedUtc)> counts, Guid userId, DateTime now) =>
        counts.AddOrUpdate(userId, (1, now), (_, current) =>
            now - current.WindowStartedUtc < _options.AuthenticatorLockout
                ? (current.Failures + 1, current.WindowStartedUtc)
                : (1, now));

    private async Task<bool> AcceptAsync(
        AuthenticatorRecord authenticator, string code, DateTime now, CancellationToken cancellationToken)
    {
        // A code is good once: the step it belongs to has to be newer than the last one accepted, and
        // moving that forward is one atomic statement, so two requests cannot both spend it.
        if (Totp.MatchingStep(authenticator.Secret, code, now) is { } step)
            return await _authenticators.TryAdvanceStepAsync(authenticator.UserId, step, cancellationToken);

        var hash = HashBackupCode(authenticator.UserId, NormalizeBackupCode(code));
        if (!authenticator.BackupCodeHashes.Contains(hash, StringComparer.Ordinal))
            return false;

        var remaining = authenticator.BackupCodeHashes.Where(other => other != hash).ToList();
        return await _authenticators.TryReplaceBackupCodesAsync(
            authenticator.UserId, authenticator.BackupCodeHashes, remaining, cancellationToken);
    }

    // ── Replacing the identity ───────────────────────────────────────────────

    /// <summary>
    /// Sets the caller's recovery authority. Needs a bound session, and works once: whoever holds a stolen
    /// device has a bound session too, so after that only <see cref="RotateRecoveryAuthorityAsync"/>, a
    /// replacement or a claim changes it.
    /// </summary>
    public async Task PutRecoveryAuthorityAsync(
        UserSession session, RecoveryAuthority authority, CancellationToken cancellationToken)
    {
        await RequireBoundAsync(session, cancellationToken);
        if (!authority.IsWellFormed)
            throw ApiException.BadRequest("invalid_authority", "That is not a recovery authority.");

        var record = new RecoveryAuthorityRecord(session.UserId, authority, UtcNow);
        if (!await ChangeAsync(session, () => _replacements.TryAddAuthorityAsync(record, cancellationToken), cancellationToken))
            throw ApiException.Conflict("authority_exists", "This account already has a recovery authority.");
    }

    /// <summary>
    /// Puts an authority for new recovery words in the current one's place, after which the old words cannot
    /// replace the identity. It gives as much power over the account as replacing the identity does, so it
    /// needs the same proof: the current words' signature, and then a code.
    /// </summary>
    public async Task RotateRecoveryAuthorityAsync(
        UserSession session, RecoveryAuthority next, byte[] signature, string? code, CancellationToken cancellationToken)
    {
        await RequireBoundAsync(session, cancellationToken);
        if (!next.IsWellFormed)
            throw ApiException.BadRequest("invalid_authority", "That is not a recovery authority.");
        var serverKey = _identity.IdentityKey
            ?? throw ApiException.ServiceUnavailable("auth_unavailable",
                "This server has no identity key, so recovery words cannot be changed on it.");

        await ChangeAsync(session, async () =>
        {
            var current = await _replacements.FindAuthorityAsync(session.UserId, cancellationToken);
            if (current is null || !Ed25519Signatures.Verify(current.Authority.PublicKey,
                    next.RotationBytes(serverKey, session.UserId, current.Authority.PublicKey), signature))
            {
                throw ApiException.Unauthorized("invalid_rotation",
                    "The recovery words could not be changed. Check that the old words are the ones for this account.");
            }

            await RequireCodeForReplacementAsync(session.UserId, code, cancellationToken);
            if (!await _replacements.TryRotateAuthorityAsync(
                    current.Authority.PublicKey, new RecoveryAuthorityRecord(session.UserId, next, UtcNow), cancellationToken))
            {
                throw ApiException.Conflict("authority_exists", "That recovery authority is already in use.");
            }

            return true;
        }, cancellationToken);
    }

    /// <summary>The lookup id of the caller's recovery authority, or null when there is none. Needs a bound session.</summary>
    public async Task<string?> GetRecoveryAuthorityLookupAsync(UserSession session, CancellationToken cancellationToken)
    {
        await RequireBoundAsync(session, cancellationToken);
        return (await _replacements.FindAuthorityAsync(session.UserId, cancellationToken))?.Authority.LookupId;
    }

    /// <summary>
    /// The recovery authority stored under a lookup id, for anybody who asks: like
    /// <see cref="GetSealedRootAsync"/>, the id cannot be guessed and only the recovery words open what is
    /// sealed. Somebody holding a device can ask too, and learns nothing they can use.
    /// </summary>
    public async Task<RecoveryAuthorityRecord> GetRecoveryAuthorityAsync(string? lookupId, CancellationToken cancellationToken)
    {
        if (IsLookupId(lookupId)
            && await _replacements.FindAuthorityByLookupAsync(lookupId!, cancellationToken) is { } found
            && await _users.FindByIdAsync(found.UserId, cancellationToken) is { Status: UserStatus.Active or UserStatus.LeftDataPreserved })
        {
            return found;
        }

        throw ApiException.NotFound("authority_not_found",
            "This server has no recovery authority for those recovery words.");
    }

    /// <summary>
    /// Checks the code that goes with the recovery words when an identity is replaced or the words are
    /// changed: from the account's
    /// authenticator, or from one it displaced within <see cref="E2eeOptions.DisplacedAuthenticatorLifetime"/>,
    /// because whoever has a stolen device can change the authenticator. None is needed when the account has
    /// none, or had none that recently. Called by <see cref="DeviceAuthService"/> only once the authority's
    /// signature is good.
    /// </summary>
    /// <remarks>
    /// The code is checked and not spent, and it may be a step already used: a stolen device holds the
    /// secret and can spend every step by trying to add a device, so the owner's code must still count. The
    /// nonce and the words' signature already make this request good only once, and the swap that follows
    /// drops every authenticator it could be from.
    /// </remarks>
    public async Task RequireCodeForReplacementAsync(Guid userId, string? code, CancellationToken cancellationToken)
    {
        var now = UtcNow;
        var oldest = now - _options.DisplacedAuthenticatorLifetime;
        List<AuthenticatorRecord?> accepted =
        [
            await _authenticators.FindAsync(userId, cancellationToken),
            .. (await _replacements.ListDisplacedAsync(userId, cancellationToken))
                .Where(displaced => displaced.DisplacedAtUtc >= oldest)
                .Select(displaced => displaced.Authenticator)
        ];
        if (accepted.Contains(null))
            return;

        code = (code ?? "").Trim();
        if (code.Length == 0)
            throw ApiException.Unauthorized("authenticator_required",
                "Replacing the identity needs a code from your authenticator, or a backup code.");
        ThrowIfLocked(_replacementFailures, userId, now);

        var hash = HashBackupCode(userId, NormalizeBackupCode(code));
        if (accepted.Any(authenticator =>
                Totp.MatchingStep(authenticator!.Secret, code, now) is not null
                || authenticator.BackupCodeHashes.Contains(hash, StringComparer.Ordinal)))
        {
            return;
        }

        CountFailure(_replacementFailures, userId, now);
        throw ApiException.Unauthorized("invalid_authenticator_code", "That code is not right, or was already used.");
    }

    /// <summary>
    /// Keeps the authenticator about to be changed, for replacing the identity. Only the oldest few are
    /// kept: changing it over and over must not push the owner's out.
    /// </summary>
    private async Task KeepDisplacedAsync(Guid userId, CancellationToken cancellationToken)
    {
        var now = UtcNow;
        await _replacements.DeleteDisplacedAsync(userId, now - _options.DisplacedAuthenticatorLifetime, cancellationToken);
        if ((await _replacements.ListDisplacedAsync(userId, cancellationToken)).Count >= MaximumDisplaced)
            return;

        await _replacements.AddDisplacedAsync(
            new DisplacedAuthenticatorRecord(userId, await _authenticators.FindAsync(userId, cancellationToken), now),
            cancellationToken);
    }

    /// <summary>
    /// Writes what guards the account, with no replacement under way, and only while the session's device is
    /// still one of its own: a request a stolen device sent just before must not land just after.
    /// </summary>
    private Task<T> ChangeAsync<T>(UserSession session, Func<Task<T>> change, CancellationToken cancellationToken) =>
        _gate.RunAsync(session.UserId, async () =>
        {
            if (await _devices.FindDeviceAsync(session.UserId, session.DeviceId!.Value, cancellationToken) is not { IsActive: true })
                throw ApiException.Unauthorized("invalid_session", "This device is no longer on the account.");
            return await change();
        }, cancellationToken);

    // ── Recovering without the authenticator ─────────────────────────────────

    /// <summary>
    /// Starts the wait after which <paramref name="deviceId"/> is let in without an authenticator
    /// code, or answers with the one already running. Called by <see cref="DeviceAuthService"/> only
    /// once the device has proved it holds <paramref name="signatureKey"/> and a certificate from the
    /// account's identity key — so only somebody with the recovery words (or a paired device) gets here.
    /// The account's devices are told at once.
    /// </summary>
    public async Task<PendingRecovery> StartRecoveryAsync(
        Guid userId, Guid deviceId, byte[] signatureKey, CancellationToken cancellationToken)
    {
        if (_options.RecoveryWait <= TimeSpan.Zero)
            throw ApiException.ServiceUnavailable("recovery_unavailable",
                "This server lets no device in without an authenticator code. Use a backup code, or add " +
                "this device from one you still have.");

        if (await _authenticators.FindAsync(userId, cancellationToken) is null)
            throw ApiException.Conflict("recovery_not_needed",
                "This account has no authenticator, so this device can sign in without waiting.");

        var record = await _recoveries.FindAsync(userId, deviceId, cancellationToken);
        if (record is null)
        {
            var running = (await _recoveries.ListAsync(userId, cancellationToken)).Count(r => !r.IsCancelled);
            if (running >= _options.MaximumPendingRecoveries)
                throw ApiException.Conflict("too_many_recoveries",
                    "Too many devices are already waiting to be added to this account.");

            var now = UtcNow;
            var started = new PendingRecoveryRecord(
                userId, deviceId, signatureKey, now, now + _options.RecoveryWait, CancelledAtUtc: null);
            if (await _recoveries.TryAddAsync(started, cancellationToken))
            {
                await PublishRecoveriesAsync(userId, cancellationToken);
                return ToPending(started);
            }

            // The same device asked twice at once; the other request started it.
            record = await _recoveries.FindAsync(userId, deviceId, cancellationToken)
                     ?? throw ApiException.Conflict("recovery_pending", "This device's wait is being started. Try again.");
        }

        if (!CryptographicOperations.FixedTimeEquals(record.SignatureKey, signatureKey))
            throw ApiException.Unauthorized("invalid_credentials", "This device could not be signed in to that account.");
        if (record.IsCancelled)
            throw RecoveryCancelled();

        return ToPending(record);
    }

    /// <summary>The waits running on the caller's account. Needs a bound session.</summary>
    public async Task<IReadOnlyList<PendingRecovery>> GetRecoveriesAsync(UserSession session, CancellationToken cancellationToken)
    {
        await RequireBoundAsync(session, cancellationToken);
        return await RunningAsync(session.UserId, cancellationToken);
    }

    /// <summary>
    /// Cancels every wait running on the caller's account, for good: those devices are never let in
    /// without a code. Needs a bound session. Returns how many there were.
    /// </summary>
    public async Task<int> CancelRecoveriesAsync(UserSession session, CancellationToken cancellationToken)
    {
        await RequireBoundAsync(session, cancellationToken);
        var cancelled = await _recoveries.CancelAllAsync(session.UserId, UtcNow, cancellationToken);
        if (cancelled > 0)
            await PublishRecoveriesAsync(session.UserId, cancellationToken);
        return cancelled;
    }

    /// <summary>
    /// Whether <paramref name="deviceId"/> may be added with no code because its wait is over. Throws
    /// while it is still running, and once it was cancelled. The wait is forgotten only once the device
    /// is registered (<see cref="OnDeviceAddedAsync"/>), so a registration refused for another reason
    /// — too many devices — does not cost the person another week.
    /// </summary>
    private async Task<bool> HasWaitedOutRecoveryAsync(
        Guid userId, Guid deviceId, byte[] signatureKey, CancellationToken cancellationToken)
    {
        if (_options.RecoveryWait <= TimeSpan.Zero)
            return false;

        var record = await _recoveries.FindAsync(userId, deviceId, cancellationToken);
        if (record is null || !CryptographicOperations.FixedTimeEquals(record.SignatureKey, signatureKey))
            return false;
        if (record.IsCancelled)
            throw RecoveryCancelled();
        if (UtcNow < record.EligibleAtUtc)
            throw ApiException.Conflict("recovery_pending",
                $"This device can be added without a code from {record.EligibleAtUtc:yyyy-MM-dd HH:mm} UTC.");

        return true;
    }

    private async Task<IReadOnlyList<PendingRecovery>> RunningAsync(Guid userId, CancellationToken cancellationToken) =>
        (await _recoveries.ListAsync(userId, cancellationToken))
        .Where(r => !r.IsCancelled)
        .Select(ToPending)
        .ToList();

    private async Task PublishRecoveriesAsync(Guid userId, CancellationToken cancellationToken) =>
        await _events.PublishAsync(E2eeEventTypes.RecoveryChanged,
            new RecoveryChangedEvent(await RunningAsync(userId, cancellationToken)), EventAudiences.Only(userId));

    private static PendingRecovery ToPending(PendingRecoveryRecord record) =>
        new(record.DeviceId, record.RequestedAtUtc, record.EligibleAtUtc);

    private static ApiException RecoveryCancelled() =>
        ApiException.Forbidden("recovery_cancelled",
            "One of your devices cancelled this device's wait. Add it from a device you still have, or with " +
            "an authenticator or backup code.");

    // ── Pairing a device that has no account yet ─────────────────────────────

    /// <summary>A device with no account posts its pairing offer. Anonymous.</summary>
    public StartPairingResponse StartPairing(byte[]? offer)
    {
        if (offer is not { Length: > 0 and <= MaximumOfferBytes })
            throw ApiException.BadRequest("invalid_pairing", $"A pairing offer is 1 to {MaximumOfferBytes} bytes.");

        return _pairings.Start(offer) is { } started
            ? new StartPairingResponse(started.PairingId, started.TakeToken, started.ExpiresAtUtc)
            : throw ApiException.ServiceUnavailable("pairing_busy", "Too many pairings are in progress. Try again shortly.");
    }

    /// <summary>A paired device (a bound session) fetches the offer to check it against the pairing code.</summary>
    public async Task<byte[]> GetPairingOfferAsync(UserSession session, string? pairingId, CancellationToken cancellationToken)
    {
        await RequireBoundAsync(session, cancellationToken);
        return _pairings.GetOffer(pairingId ?? "")
            ?? throw ApiException.NotFound("pairing_not_found", "No open pairing has that code. It may have expired.");
    }

    /// <summary>A paired device (a bound session) answers with an approval sealed to the new device.</summary>
    public async Task<MessageResponse> ApprovePairingAsync(
        UserSession session, string? pairingId, byte[]? approval, CancellationToken cancellationToken)
    {
        await RequireBoundAsync(session, cancellationToken);

        if (approval is not { Length: > 0 } || approval.Length > _options.MaximumPairingApprovalBytes)
            throw ApiException.BadRequest("invalid_pairing",
                $"A pairing approval is 1 to {_options.MaximumPairingApprovalBytes} bytes.");

        return _pairings.Approve(pairingId ?? "", approval)
            ? new MessageResponse("The new device can finish pairing now.")
            : throw ApiException.NotFound("pairing_not_found", "No open pairing has that code. It may have expired.");
    }

    /// <summary>The new device collects the approval, once. Null until a paired device approves. Anonymous.</summary>
    public byte[]? TakePairingApproval(string? pairingId, string? takeToken) =>
        _pairings.TakeApproval(pairingId ?? "", takeToken ?? "");

    // ── When an identity goes ────────────────────────────────────────────────

    /// <summary>
    /// An identity reset (a claim): the vault was sealed for an identity that no longer exists here, and
    /// the authenticator and the recovery authority guarded it. An erased account is
    /// <see cref="OnErasedAsync"/>, which keeps the authority.
    /// </summary>
    public async Task OnIdentityResetAsync(Guid userId, CancellationToken cancellationToken)
    {
        await _vaults.DeleteAsync(userId, cancellationToken);
        await _authenticators.DeleteAsync(userId, cancellationToken);
        await _recoveries.DeleteAllAsync(userId, cancellationToken);
        await _replacements.DeleteAllAsync(userId, cancellationToken);
        _failures.TryRemove(userId, out _);
        _replacementFailures.TryRemove(userId, out _);
    }

    /// <summary>
    /// An erased account: the vault, the authenticator and the recovery waits go, but the identity key is
    /// kept, so the recovery authority is kept with it, and so are the authenticators already displaced.
    /// The current authenticator (or the fact that there was none) is displaced like one that is changed:
    /// somebody who erases an account and registers the id again with the old identity key cannot, by
    /// that, take the owner's recovery words or their code away. Runs under <see cref="AccountGate"/> like
    /// the other writes; callers hold no gate.
    /// </summary>
    public Task OnErasedAsync(Guid userId, CancellationToken cancellationToken) =>
        _gate.RunAsync(userId, async () =>
        {
            await KeepDisplacedAsync(userId, cancellationToken);
            await _vaults.DeleteAsync(userId, cancellationToken);
            await _authenticators.DeleteAsync(userId, cancellationToken);
            await _recoveries.DeleteAllAsync(userId, cancellationToken);
            _failures.TryRemove(userId, out _);
            _replacementFailures.TryRemove(userId, out _);
            return true;
        }, cancellationToken);

    /// <summary>
    /// A replacement dropped all of that in the same transaction that stored the new identity, and what is
    /// there now is the new identity's: only the counts are left to clear.
    /// </summary>
    public Task OnIdentityReplacedAsync(Guid userId, CancellationToken cancellationToken)
    {
        _failures.TryRemove(userId, out _);
        _replacementFailures.TryRemove(userId, out _);
        return Task.CompletedTask;
    }

    /// <summary>
    /// A device joined the account — after its wait, or with a code after all: it is not waiting any
    /// more. A cancelled wait is kept, so the device it named can never be let in by it.
    /// </summary>
    public async Task OnDeviceAddedAsync(DeviceRecord device, CancellationToken cancellationToken)
    {
        if (await _recoveries.FindAsync(device.UserId, device.DeviceId, cancellationToken) is { IsCancelled: false }
            && await _recoveries.DeleteAsync(device.UserId, device.DeviceId, cancellationToken))
        {
            await PublishRecoveriesAsync(device.UserId, cancellationToken);
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static bool IsLookupId(string? lookupId) =>
        lookupId is { Length: LookupIdLength } && lookupId.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    /// <summary>Backup codes are typed by hand: case, spaces and hyphens are forgiven.</summary>
    private static string NormalizeBackupCode(string? code) =>
        new((code ?? "").Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    /// <summary>
    /// SHA-256 over the account and the code. Not a slow hash: a backup code is random and long
    /// enough (8 characters at the least) that there is nothing to stretch, and the account in the
    /// hash keeps two accounts' codes from being compared.
    /// </summary>
    private static string HashBackupCode(Guid userId, string code) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"raindrop/backup-code/v1\n{userId:D}\n{code}")));

    private async Task RequireBoundAsync(UserSession session, CancellationToken cancellationToken)
    {
        await RequireActiveAsync(session, cancellationToken);
        if (session.DeviceId is null)
            throw ApiException.Forbidden("device_required",
                "This needs a session bound to one of your devices. Sign in from a device that has your keys.");
    }

    private async Task RequireActiveAsync(UserSession session, CancellationToken cancellationToken)
    {
        var user = await _users.FindByIdAsync(session.UserId, cancellationToken);
        if (user is null || user.Status != UserStatus.Active)
            throw ApiException.Unauthorized("invalid_session", "This account is no longer a member of the server.");
    }
}
