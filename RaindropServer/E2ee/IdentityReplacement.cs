using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace RaindropServer.E2ee;

/// <summary>Why an account's identity key changed.</summary>
public enum IdentityResetReason
{
    Unknown = 0,

    /// <summary>The server's owner let a new identity take the account over (<see cref="AccountClaimService"/>).</summary>
    Claimed = 1,

    /// <summary>The person replaced it with their recovery words.</summary>
    RecoveryWords = 2
}

/// <summary>
/// A key only a person's recovery words can open, which approves replacing their identity. Their devices
/// hold everything else about the identity but not this, which is what tells the person from somebody
/// holding a device stolen while unlocked.
/// </summary>
/// <param name="LookupId">The name it is fetched by with nothing but the words; unrelated to the vault's.</param>
/// <param name="PublicKey">Ed25519, 32 bytes: what a replacement is checked against.</param>
/// <param name="SealedKey">The private half, sealed for the words. Opaque here.</param>
public sealed record RecoveryAuthority(string LookupId, byte[] PublicKey, byte[] SealedKey)
{
    private static readonly byte[] Context = "raindrop/identity-replacement/v1\n"u8.ToArray();
    private static readonly byte[] RotationContext = "raindrop/recovery-authority-rotation/v1\n"u8.ToArray();
    private const int MaximumSealedKeyBytes = 256;

    /// <summary>Whether it has the shape the Rust core gives one.</summary>
    public bool IsWellFormed =>
        LookupId is { Length: 32 } && LookupId.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
        && PublicKey is { Length: 32 }
        && SealedKey is { Length: > 0 and <= MaximumSealedKeyBytes };

    /// <summary>
    /// The exact bytes the current authority signs to approve a replacement that puts this one in its
    /// place: the context, then every field with its length before it. Mirrors
    /// <c>Replacement::signed_bytes</c> in the Rust core.
    /// </summary>
    public byte[] ReplacementBytes(byte[] serverKey, Guid userId, byte[] nonce, byte[] certificate) =>
        SignedFields(Context,
            serverKey, Encoding.UTF8.GetBytes(userId.ToString("D")), nonce, SHA256.HashData(certificate),
            Encoding.UTF8.GetBytes(LookupId), PublicKey, SHA256.HashData(SealedKey));

    /// <summary>
    /// The exact bytes the current authority signs to hand over to this one with the identity unchanged. It
    /// names the authority that goes, so it is good once. Mirrors <c>Rotation::signed_bytes</c> in the Rust core.
    /// </summary>
    public byte[] RotationBytes(byte[] serverKey, Guid userId, byte[] currentKey) =>
        SignedFields(RotationContext,
            serverKey, Encoding.UTF8.GetBytes(userId.ToString("D")), currentKey,
            Encoding.UTF8.GetBytes(LookupId), PublicKey, SHA256.HashData(SealedKey));

    private static byte[] SignedFields(byte[] context, params byte[][] fields)
    {
        var output = new List<byte>(context);
        foreach (var field in fields)
        {
            var length = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(length, checked((ushort)field.Length));
            output.AddRange(length);
            output.AddRange(field);
        }

        return [.. output];
    }
}

/// <param name="UserId">The account it belongs to.</param>
/// <param name="Authority">The authority.</param>
/// <param name="CreatedAtUtc">When it was set.</param>
public sealed record RecoveryAuthorityRecord(Guid UserId, RecoveryAuthority Authority, DateTime CreatedAtUtc);

/// <summary>Proof, inside a sign-in, that the recovery words approve a new identity.</summary>
/// <param name="Signature">The current authority's signature over <see cref="RecoveryAuthority.ReplacementBytes"/>.</param>
/// <param name="Next">The authority that takes over, sealed for the new recovery words.</param>
public sealed record IdentityReplacementProof(byte[] Signature, RecoveryAuthority Next);

/// <summary>
/// An authenticator an account no longer uses, kept for a while for replacing its identity only: a stolen
/// device can change the authenticator, and must not lock the owner out by doing it.
/// </summary>
/// <param name="UserId">The account.</param>
/// <param name="Authenticator">What was in place, or null when there was none.</param>
/// <param name="DisplacedAtUtc">When it was changed.</param>
public sealed record DisplacedAuthenticatorRecord(
    Guid UserId, AuthenticatorRecord? Authenticator, DateTime DisplacedAtUtc);

/// <summary>Everything an identity replacement writes.</summary>
/// <param name="Identity">The new identity key, with when and why it was set.</param>
/// <param name="Device">The new identity's first device.</param>
/// <param name="CurrentAuthorityKey">The authority that approved it; the swap happens only while it is still in place.</param>
/// <param name="Next">The authority that takes over.</param>
public sealed record IdentitySwap(
    UserIdentityRecord Identity, DeviceRecord Device, byte[] CurrentAuthorityKey, RecoveryAuthorityRecord Next);

/// <summary>Persistence for recovery authorities, displaced authenticators, and the swap they approve.</summary>
public interface IIdentityReplacementStore
{
    Task<RecoveryAuthorityRecord?> FindAuthorityAsync(Guid userId, CancellationToken cancellationToken);

    Task<RecoveryAuthorityRecord?> FindAuthorityByLookupAsync(string lookupId, CancellationToken cancellationToken);

    /// <summary>Stores an account's first authority. Returns false, changing nothing, when it has one or the lookup id is taken.</summary>
    Task<bool> TryAddAuthorityAsync(RecoveryAuthorityRecord authority, CancellationToken cancellationToken);

    /// <summary>
    /// Puts <paramref name="next"/> in the place of the account's authority whose public key is
    /// <paramref name="currentKey"/>. Returns false, changing nothing, when that one is no longer the
    /// account's or the new lookup id is taken.
    /// </summary>
    Task<bool> TryRotateAuthorityAsync(byte[] currentKey, RecoveryAuthorityRecord next, CancellationToken cancellationToken);

    /// <summary>The account's displaced authenticators, oldest first.</summary>
    Task<IReadOnlyList<DisplacedAuthenticatorRecord>> ListDisplacedAsync(Guid userId, CancellationToken cancellationToken);

    Task AddDisplacedAsync(DisplacedAuthenticatorRecord displaced, CancellationToken cancellationToken);

    /// <summary>Forgets those displaced before <paramref name="beforeUtc"/>.</summary>
    Task DeleteDisplacedAsync(Guid userId, DateTime beforeUtc, CancellationToken cancellationToken);

    /// <summary>Forgets the account's authority and displaced authenticators.</summary>
    Task DeleteAllAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Puts a new identity in the old one's place, all of it or none: the identity key, the authority,
    /// every old device revoked and the new one added, and the old vault, authenticators and waits gone.
    /// Returns false, changing nothing, when the authority that approved it is no longer the account's,
    /// or the new authority's lookup id or the device's id is taken.
    /// </summary>
    Task<bool> TrySwapAsync(IdentitySwap swap, CancellationToken cancellationToken);
}
