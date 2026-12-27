# End-to-end encryption: identities, devices and the delivery service

Raindrop's end-to-end encryption uses MLS (RFC 9420), run entirely on clients by the Rust core in
[`RaindropCrypto/`](../../RaindropCrypto/docs/README.md). The server never holds a private key. This page
covers what the server stores and does: people's public identity keys and devices, the ways back into an
account, and the service that orders and passes on each channel's MLS traffic, which it cannot read.

## Contents

- [Overview](#overview)
  - [What is encrypted](#what-is-encrypted)
  - [What stays visible to the server](#what-stays-visible-to-the-server)
  - [What the server can and cannot do](#what-the-server-can-and-cannot-do)
  - [Code and capabilities](#code-and-capabilities)
- [The model](#the-model)
- [Identity vault, authenticator and pairing](#identity-vault-authenticator-and-pairing)
  - [The vault](#the-vault)
  - [Member profiles](#member-profiles)
  - [The authenticator](#the-authenticator)
  - [The pairing relay](#the-pairing-relay)
  - [The rate limit](#the-rate-limit)
  - [Not built](#not-built)
- [Getting back into an account](#getting-back-into-an-account)
  - [Recovering without the authenticator](#recovering-without-the-authenticator)
  - [Reclaiming an account](#reclaiming-an-account)
- [Replacing the identity](#replacing-the-identity)
  - [The recovery authority](#the-recovery-authority)
  - [The request](#the-request)
  - [The authenticator code](#the-authenticator-code)
  - [The swap](#the-swap)
  - [One change at a time](#one-change-at-a-time)
  - [What contacts see](#what-contacts-see)
  - [Limits of a replacement](#limits-of-a-replacement)
- [What a claim and an erasure remove](#what-a-claim-and-an-erasure-remove)
- [The delivery service](#the-delivery-service)
  - [What it can see](#what-it-can-see)
  - [The rules](#the-rules)
  - [Joining](#joining)
  - [Key packages](#key-packages)
- [Recovering a broken group](#recovering-a-broken-group)
  - [How a reset works](#how-a-reset-works)
  - [Cooldown, managers and bans](#cooldown-managers-and-bans)
  - [What a reset does not change](#what-a-reset-does-not-change)
- [API](#api)
  - [`DeviceService`](#deviceservice)
  - [`DeliveryService`](#deliveryservice)
  - [Error codes](#error-codes)
- [Events](#events)
- [Storage](#storage)
- [Seams for plugins](#seams-for-plugins)

## Overview

### What is encrypted

| Part | State |
|---|---|
| Identity layer | Implemented (this page) |
| MLS delivery service | Implemented (this page) |
| Text messages | Implemented, see [Messages](messages.md#end-to-end-encryption) |
| Message updates (edits, reactions) | Implemented, see [Messages](messages.md#edits-reactions-and-replies) |
| Files | Implemented, see [Attachments](attachments.md) |
| Voice | Implemented, see [Voice](voice.md#end-to-end-encrypted-calls) |
| Camera video | Implemented, on the same key as voice, see [Voice](voice.md#camera-video) |
| Screen sharing | Implemented, on the same key as voice, see [Voice](voice.md#screen-sharing) |

A call's camera video and screen shares are encrypted with the same key as its voice. There is one exported
secret (`raindrop/voice/v1`) per call per epoch, in one key slot, and it covers every track, including the
sound of a shared window. A second label for video would not help: LiveKit's shared-key provider holds one key
per ring slot for the whole room, so moving a participant to a new slot moves their microphone, camera and
share together. That is why neither camera video nor screen sharing needed any change on this page.

Each file is encrypted under a key of its own, which travels inside the message. A message carrying files is
attested under `raindrop/message-attestation/v2`, which also binds each file's id and ciphertext hash
([Messages](messages.md#reporting-an-encrypted-message)).

### What stays visible to the server

The server sees metadata:

- who talks in which channel and call, when, and roughly how much
- whether a camera is on, whether someone is sharing a screen or a window, and whether the share has sound
- channel names, topics and categories
- a file's declared extension and its exact size, which is what the owner's attachment rules are enforced on

It also stores what a reporter reveals when they report a message
([Messages](messages.md#reporting-an-encrypted-message)).

### What the server can and cannot do

| It can | It cannot |
|---|---|
| Refuse to store or deliver things (denial of service) | Sign as a user or read what they encrypt |
| See who has how many devices, and when they were added | Add a device to a user whose identity key is pinned: it cannot produce the certificate |
| Let a new identity take an account over with a claim code its owner issued (`reclaim`) | Do it quietly, or read what the old identity could: the reset is announced to everyone and old history stays sealed |
| Hold a person's recovery authority and check a replacement of their identity against it | Open what is sealed in it, or approve a replacement itself: only the recovery words can sign one |

### Code and capabilities

The code is in [`RaindropServer/E2ee/`](../RaindropServer/E2ee). On the wire it is
`raindrop.v1.DeviceService` and `raindrop.v1.DeliveryService`
([`devices.proto`](../../RaindropProto/raindrop/v1/devices.proto),
[`delivery.proto`](../../RaindropProto/raindrop/v1/delivery.proto)), served by
[`E2eeServices.cs`](../RaindropServer.Grpc/Services/E2eeServices.cs).

`GetServerInfo` advertises these capabilities:

| Capability | Meaning |
|---|---|
| `e2ee.devices.v1` | The server keeps identities and devices |
| `e2ee.delivery.v1` | It runs the MLS delivery service |
| `e2ee.group-reset.v1` | Groups have generations: a broken group is [replaced](#recovering-a-broken-group), and every commit is attributed to its device |
| `e2ee.voice.v1` | Calls are end-to-end encrypted, so clients refuse to join one they cannot encrypt |
| `identity.replacement.v1` | A person can [replace their identity](#replacing-the-identity) with their recovery words |

## The model

- **One identity key per user** (Ed25519). The private half is derived from the person's root secret on their
  devices and is never stored. The server stores the public half so other users can fetch it, and clients pin
  it: trust on first use, with safety numbers to verify.
- **One device record per device.** A device has its own Ed25519 MLS signature key and a certificate in which
  the identity key binds that key to `(user id, device id)`. The format is in
  [`DeviceCertificate`](../RaindropServer/E2ee/DeviceCertificate.cs), and the same bytes go into the device's
  MLS credential.
- **The first device a user signs in with establishes their identity key.** After that, a certificate signed
  by any other key is refused with `identity_mismatch`.
- **A device key opens a session, already bound to that device.** There are no passwords: a device signs a
  one-time challenge in `CompleteAuth` ([signing in](users.md#signing-in-with-a-device-key)). Changing what
  the account's encryption depends on, such as revoking another device or approving a pairing, needs a bound
  session, and so does leaving the server.

`RegisterDevice` only re-confirms the session's own device, and answers `certificate_mismatch` for any other
certificate. A new device always comes in through `CompleteAuth`, where the authenticator is asked for, so a
session cannot be used to add one without it.

The server's checks are defence in depth. The guarantee comes from the clients, which verify every certificate
and identity key against what they pinned, so they catch a server that lies about keys.

## Identity vault, authenticator and pairing

These are in `E2ee/AccountSecurityService` and served by `DeviceService`. They go with
[signing in with a device key](users.md#signing-in-with-a-device-key), and the client uses all of them
([its identity doc](../../RaindropClient/docs/identity.md)).

### The vault

The server stores two blobs for a person, both produced by the Rust core
([Root identity](../../RaindropCrypto/docs/root-identity.md)) and opaque here:

- the root secret, sealed under their recovery key (at most 256 bytes)
- their vault, which holds the server list, device names and pinned identities, sealed under the root (at most
  `E2eeOptions.MaximumVaultBytes`, 256 KiB)

`PutIdentityVault` and `GetIdentityVault` need a bound session. `GetSealedRoot(lookup_id)` is anonymous,
because it is what a device holding only the recovery words calls first. It returns the vault beside the sealed
root, so that the device learns every server the person is on at once, before it can sign in to any. The vault
opens only with the root.

The lookup id is 128 bits derived from the recovery key and this server's identity key (32 lower-case hex
characters). It is unique per server, and what it returns opens only with that recovery key. A lookup id already
in use by another account is refused (`invalid_vault`). Asking for one that has nothing stored is
`vault_not_found`.

### Member profiles

A member's picture and "about" line (`MemberService.SetProfile`, see [Members](members.md#profiles)) are sealed
on the device in RaindropCrypto's `RDPF` format
([Wire contracts](../../RaindropCrypto/docs/wire-contracts.md#member-profile)) and are opaque here. The server
checks only the size (64 KiB). The key is derived from the root secret and this server's identity key (context
`raindrop/root/profile-key/v1\n`). It reaches other members inside encrypted messages as
`MessagePayload.profile_key`, which the server never sees.

### The authenticator

The recovery words are enough to derive an account's identity key, and so to certify a new device. An
authenticator (RFC 6238 TOTP: SHA-1, 30 s, six digits, in `Security/Totp.cs`) is the second thing a device new
to the account must present in `CompleteAuth`, so that leaked words alone do not open the account.

- A registered device never needs a code. Neither does the first device of a new account.
- The code is checked only after the device's certificate has proved it holds the account's identity key, so
  nobody else can try a code or learn that an account has an authenticator.
- A code is good once: the 30-second step it belongs to must be newer than the last one accepted
  (`IAuthenticatorStore.TryAdvanceStepAsync`, one atomic statement). One step either side of now is accepted.
- Five wrong codes (`MaximumAuthenticatorFailures`) lock adding devices for the rest of a fifteen-minute window
  (`AuthenticatorLockout`), counted in memory per account. Until then even the right code is
  `authenticator_locked`.
- `EnrollAuthenticator` needs a bound session and a current code from the new secret (20 to 64 bytes). It does
  not ask for the old one, so any device still paired can replace a lost authenticator. `DisableAuthenticator`
  needs a bound session.
- Up to ten one-time backup codes may be enrolled, each 8 to 32 letters and digits (case, spaces and hyphens
  are ignored). They are stored as SHA-256 over the account and the code, and each stands in for a code once.

The secret is the one thing in this area the server can read, because it needs it to check a code. The client
keeps it out of the vault and hands it to a newly paired device only over the pairing channel. That is why
pairing needs no code typed: the new device computes one.

### The pairing relay

`IPairingRelay` holds pairings in memory:

1. A device with no account anywhere calls `StartPairing` (anonymous, offer at most 1 KiB) and gets a pairing
   id for its pairing code plus a 256-bit take token.
2. A paired device calls `GetPairingOffer` and then `ApprovePairing` (approval at most 512 KiB), both from a
   bound session.
3. The new device polls `TakePairingApproval` (anonymous, needs the token), which hands the approval over once.

Pairings last `PairingLifetime` (5 min) and at most `MaximumOpenPairings` (1000) are open at once
(`pairing_busy` beyond that). Everything carried is opaque: the pairing code commits to the offer, and the
approval is sealed to the new device. A member who guessed a pairing id could at worst stop that pairing from
completing.

### The rate limit

`Security/RequestThrottle` limits calls made without a session. `BeginAuth`, `CompleteAuth`,
`RequestRecovery`, `GetSealedRoot`, `GetRecoveryAuthority`, `StartPairing`, `CheckUsername` and
`GetUserStatus` share one limit of `AnonymousRequestsPerMinute` (60) per remote address, in a fixed one-minute
window kept in memory. Beyond it the answer is `rate_limited` (`RESOURCE_EXHAUSTED`) with a
`google.rpc.RetryInfo` giving the time left in the window. `TakePairingApproval` is polled and is not counted.

Everybody behind one address shares the limit. An IPv6 caller is counted by its /64, and an IPv4-mapped IPv6
address as the IPv4 one (`Security/CallerAddress`, also used by the dashboard's sign-in limit).

### Not built

- Telling a person's connected devices that a pairing is waiting. They open it from settings and type or scan
  the code.
- Device names on the server. Names are meant to live in the vault, where only the person's own devices read
  them.

## Getting back into an account

There are three ways back in, depending on what is left:

| The person still has | They use |
|---|---|
| The recovery words, but no device, authenticator or backup code | [A recovery wait](#recovering-without-the-authenticator) |
| Nothing | [A claim code](#reclaiming-an-account) from the server's owner |
| The recovery words, and a paired device was stolen while unlocked | [A replacement identity](#replacing-the-identity) |

### Recovering without the authenticator

Someone who has the recovery words but lost every device, the authenticator and its backup codes would
otherwise be shut out. `UserService.RequestRecovery` (anonymous, rate-limited) lets such a device ask to be let
in after a wait, `E2eeOptions.RecoveryWait` (`users.recoveryWaitDays`, a week by default).

- **Proof.** It is proven exactly like `CompleteAuth` (`DeviceAuthService.ProveAsync`): a `BeginAuth` nonce
  signed by the device, and a certificate from the account's identity key (`identity_mismatch` otherwise). So
  only someone holding the identity, which in practice means the words, can start one.
- **The clock.** The wait is stored per device (`IRecoveryStore`, `raindrop_pending_recoveries`) with the
  device key that proved it. Asking again answers with the same wait and never restarts the clock. At most
  `MaximumPendingRecoveries` (5) run on one account (`too_many_recoveries`).
- **The account is told at once.** `e2ee.recovery.changed`, sent to the account only, carries every running
  wait. Any bound session of the account can read them (`DeviceService.GetRecoveryStatus`) and cancel them all
  (`CancelRecovery`). A cancelled wait is kept, so it can never let in the device it named
  (`recovery_cancelled`). That device needs a code, like any other.
- **Getting in.** `CompleteAuth` with no code answers `recovery_pending` until `eligible_at`. After that it
  lets the device in, but only the same device id and key. The wait is forgotten once the device is registered
  (`OnDeviceAddedAsync`), whether it waited or gave a code after all. A registration refused for another reason
  (`too_many_devices`) therefore does not cost the person another week.
- **Refusals.** `recovery_not_needed` means the account has no authenticator, or the device is already on it.
  `recovery_unavailable` means the server's wait is zero, so nobody gets in without a code.

With this in place, leaked words alone still do not open the account while the owner has a device to say no
with. Someone who has the words when all of the owner's devices are gone does get in after the wait, and that is
also exactly the person this is for. A server owner who would rather nobody could sets the wait to zero.

### Reclaiming an account

This is the last resort, for someone who lost every device and the recovery words, so that nothing of theirs
can prove the account is theirs. The server's owner, once satisfied it is really them, runs
`reclaim <username>` in the console ([`AccountClaimService`](../RaindropServer/E2ee/AccountClaimService.cs)).

1. **Issuing.** The command prints a claim code, `RDC1-<user id>-<32 hex>`. It works once, for
   `E2eeOptions.ClaimLifetime` (a day), and is kept hashed in memory. There is one per account: a new one
   replaces the old, and a restart forgets them all. The account must be active or have left with its data
   preserved. Nothing about the account changes until the code is redeemed.
2. **Redeeming.** The person's new identity redeems it in `CompleteAuth` (`claim_code`): a device certifying
   itself for that account id with the new identity key (the client's `create_identity_from_root_for`), proven
   like any sign-in. `invalid_claim` covers a wrong, spent or lapsed code, another account's code, and a device
   already on the account.
3. **The reset.** The code is spent first and the account's sessions end. Then
   `DeviceService.ResetIdentityForClaimAsync` resets the old identity: devices revoked, the identity key,
   vault, authenticator and recovery waits dropped, and `e2ee.identity.reset` sent to every member. The new
   certificate becomes the account's identity and the session opens.

The account keeps its id, username, roles and authorship. Encrypted history from before stays unreadable to the
new identity, which is what forward-only history means.

This gives the owner no power they lacked, since they can rewrite the database. It makes using that power
visible, which a hand-edited row would not be.

The [owner dashboard](dashboard.md#recovering-an-account) issues the same code from a browser, by username or
account id, after showing the account so the owner can be sure it is the right one. Outstanding codes can be
listed (`AccountClaimService.ListPending`: who, issued and expiry, never the code) and withdrawn (`Cancel`),
from the dashboard or with `reclaims` and `reclaim-cancel <user>` in the console.

## Replacing the identity

This is for a person whose paired device was stolen while unlocked. Every paired device holds the root secret,
the recovery seed and the authenticator's secret, so the thief can prove all of those. They do not have the 24
words or the backup codes. The person types their old words (and a code, if the account has an authenticator)
on a device of their own and gets a new root on the server. The account keeps its id, username, roles and
authorship, and the thief's devices and sessions are shut out.

The client side is in [its identity doc](../../RaindropClient/docs/identity.md#replacing-the-identity). The key
and the signature are RaindropCrypto's
([Wire contracts](../../RaindropCrypto/docs/wire-contracts.md#recovery-authority-and-identity-replacement-signature)).
The code is `E2ee/IdentityReplacement.cs`, `E2ee/AccountGate.cs`, `DeviceAuthService.ReplaceIdentityAsync` and
`AccountSecurityService`. The capability is `identity.replacement.v1`.

### The recovery authority

The recovery authority is an Ed25519 public key, its private half sealed so that only the words open it (opaque
here, at most 256 bytes), and a lookup id (32 lower-case hex characters, unrelated to the vault's). An account
has one, in `raindrop_recovery_authorities`.

- **`PutRecoveryAuthority`** needs a bound session and works once. A thief's device has a bound session too, so
  after that only a rotation, a replacement or a claim code changes it. It answers `authority_exists` when the
  account has one or the lookup id is taken, and `invalid_authority` for one not of that shape.
- **`GetRecoveryAuthorityStatus`** (bound) says whether there is one.
- **`GetRecoveryAuthority(lookup_id)`** is anonymous and throttled like `GetSealedRoot`. A device holding only
  the words calls it, and gets the account id and the authority, or `authority_not_found`.
- **`RotateRecoveryAuthority`** (bound) puts the authority for new words in the current one's place, so the old
  words can no longer replace the identity. It takes the same proof as a replacement: the current words'
  signature over `RecoveryAuthority.RotationBytes`, then an [authenticator code](#the-authenticator-code) on the
  same terms.
  - `invalid_rotation`: there is no authority, or the signature is not the current one's.
  - `invalid_authority`: the next one is not of the right shape.
  - `authority_exists`: the next one's lookup id is taken.
  - The swap is `TryRotateAuthorityAsync`, which replaces only the authority whose key signed.

### The request

A replacement is `CompleteAuth` with `identity_replacement`, which cannot be combined with `claim_code`. The
new device certifies itself with the new identity key for the account's id. The authority's signature covers the
server's key, the account, the nonce, the certificate and the next authority
([format](../../RaindropCrypto/docs/wire-contracts.md#recovery-authority-and-identity-replacement-signature)).
The `next` authority is sealed for the person's new words.

These are all the same `invalid_replacement`, so a caller learns nothing from the refusal:

- a bad signature, or no authority
- the same identity key as the current one
- a device already on the account
- an account that is neither active nor left with its data preserved

### The authenticator code

The code is asked for only after the signature is good, so only somebody with the words gets to try one. When
the account has an authenticator, `authenticator_code` is needed (`authenticator_required`,
`invalid_authenticator_code`, `authenticator_locked`).

- **Which codes count.** The current authenticator's, or a backup code. Those of an authenticator the account
  displaced in the last `E2eeOptions.DisplacedAuthenticatorLifetime` (30 days) count too, because a thief can
  change the authenticator.
- **What is kept.** Enrolling or disabling one keeps what it replaces in `raindrop_displaced_authenticators`,
  including the fact that there was none. If the account had no authenticator at some point in those 30 days,
  the words alone are enough. Only the oldest five are kept (`MaximumDisplaced`), so changing it over and over
  cannot push the owner's out.
- **The code is checked and not spent**, since the swap drops every authenticator it could be from. Its TOTP
  step need not be later than the last one used. A stolen device holds the secret and could spend every step by
  trying to add a device, and the owner's code must still count. The nonce and the words' signature already
  make the request good only once.
- **Wrong codes are counted apart** from those for adding a device, with the same limits, so a thief cannot
  lock the owner out of replacing by failing at the other.

### The swap

`IIdentityReplacementStore.TrySwapAsync` does this in one transaction:

1. It puts the new authority in place, but only while the one that approved is still there. Of two
   replacements approved by one authority, the second finds it gone.
2. It changes the identity key, with `reset_at` and the reason.
3. It revokes every old device and adds the new one.
4. It drops the vault, authenticator, recovery waits and displaced authenticators.

A lookup id or device id already taken refuses it as `invalid_replacement`, changing nothing.

Once the swap commits, the account's sessions end before the first clean-up step. The old devices' key packages
and push targets go. The new identity is announced: `e2ee.identity.reset` with the reason `recovery_words`, then
`e2ee.device.added`. The person writes a new vault and authenticator afterwards.

The caller cannot undo a committed swap by hanging up. The swap runs with no cancellation token, and everything
after it (ending sessions, per-device clean-up, the `identity_reset` event, opening the new session) ignores the
caller's token too. A listener that fails is reported and stepped over. A swap that throws also ends all the
account's sessions, since it may have committed. Redeeming a claim code works the same way from the moment the
code is spent.

### One change at a time

`AccountGate` is a per-account lock (64 shared slots) around signing a device in, replacing the identity and
every write that guards the account (vault, authenticator, authority). Those writes first check that the
session's device is still active. A request a thief's device sent just before the swap therefore cannot land
just after it and put the old identity, or the thief's authenticator, back.

### What contacts see

Contacts see a changed key, which they decide on themselves. `ListDevices` and the event carry when and why the
key changed (`claimed` or `recovery_words`). That is the server's word: a reason to compare safety numbers,
never proof.

### Limits of a replacement

- What the thief's device already holds stays readable.
- Until an account has an authority, a device holding the account could set one first. The client sets one as
  soon as it first reaches a server with the capability.
- The thief can leave the server or erase the account before being shut out. Erasing does not take the
  authority.
- A claim code (`reclaim`) still resets everything, the authority included, and is the way back when the words
  are lost.

## What a claim and an erasure remove

| | Claimed by a new identity | Erased |
|---|---|---|
| Devices | Revoked | Revoked |
| Vault, authenticator, recovery waits | Dropped | Dropped |
| Public identity key | Dropped | Kept |
| Recovery authority | Dropped | Kept |
| Displaced authenticators | Dropped | Kept for 30 days, with the current one moved among them |
| Listener | `OnIdentityResetAsync` | `IDeviceListener.OnErasedAsync`, which by default is a reset |

An erased account keeps what is bound to its public identity key: the key, the recovery authority (a random
public key, a sealed blob and a lookup id) and the displaced authenticators. The account's id can come back
only with that identity, so nobody else can take it over along with the roles and messages tied to it.

It also means a thief who erases the account and registers the id again with the old identity key cannot take
the owner's recovery words away. `PutRecoveryAuthority` still answers `authority_exists`, and the owner's words
replace the identity on the re-registered account. They need the code of the authenticator the erasure
displaced, just as after a change of authenticator.

While the account is still erased, a replacement is `invalid_replacement` and `GetRecoveryAuthority` answers
`authority_not_found`, as for any account that is not active or preserved.

`AccountSecurityService.OnErasedAsync` runs under `AccountGate`. Nothing else deletes these rows: a claim is
the only path that drops the identity key, and the user row is never deleted, only turned into a tombstone.

## The delivery service

[`MlsDeliveryService`](../RaindropServer/E2ee/MlsDeliveryService.cs) runs the groups. Every channel has at most
one MLS group at a time, named by the channel and its generation. The group id is:

- for generation 0 (every group that was never reset), the channel UUID as 16 big-endian bytes
- for any later one, those 16 bytes followed by the generation as 8 big-endian bytes

`MlsFraming.GroupIdFor` builds it, and the client's `groupIdForChannel` builds the same bytes. The server is
never a member of any group.

### What it can see

[`MlsFraming`](../RaindropServer/E2ee/MlsFraming.cs) reads only the cleartext MLS envelope:

- the wire format
- for group messages: the group id, the epoch, the content type (application, proposal or commit) and, for
  public messages only, the sender type
- for a group info: the group id and epoch

Everything else is opaque bytes. Key packages, Welcomes and group infos must be RFC 9420 `MLSMessage`s, so a
key package is wrapped with wire format `key_package` and never sent bare.

### The rules

**One commit per epoch.** A commit is accepted only if it was made in the group's current epoch. Accepting it
advances the epoch and appends it to the log in one transaction, and the log's key `(channel_id, epoch)` makes
the database itself refuse a second commit for an epoch. The loser gets `epoch_conflict`: it discards its
pending commit, syncs, processes the winner, and retries if the change is still needed. So every member sees
the same epochs and a group cannot fork.

A submit can fail in a way that does not say whether the server took the commit, such as a timeout or a dropped
connection. The client then keeps the commit pending and settles it by syncing. The server must therefore relay
commit bytes exactly as stored, because clients match their own commit's echo by the SHA-256 of its bytes.

**Only devices take part.** Every call needs a session [bound to a device](#the-model), so nothing short of a
device's key can read a group's commits or claim anybody's key packages. A revoked device is refused even if a
session of it somehow survived.

**Access is the membership policy's.** [`IE2eeMembershipPolicy`](../RaindropServer/E2ee/IE2eeMembershipPolicy.cs)
decides who belongs in a channel's group. By default that is everyone with `view_channel`, plus `connect` for a
voice channel. For a [direct channel](channels.md#direct-messages) it is only its two members, whatever roles
anybody holds, the owner included. The policy is consulted:

- on every request (anybody else gets `channel_not_found`, as elsewhere)
- for every fan-out
- for every Welcome delivered
- for every device claimed or welcomed

Somebody who loses access stops receiving the group's traffic immediately. A member a moderator
[kicked or banned](members.md#removing-members-kick-and-ban) is no longer active, so the roster leaves them out
and the policy grants them nothing. `member.left` triggers a reconcile, and the members commit them out of every
channel's group, with no per-channel `BanFromGroup` needed.

**Removal is the members' job.** The server cannot change a group. When roles, memberships or devices change, or
a member joins or leaves, `GroupMembershipReconciler` sends `e2ee.group.reconcile` to every group's members.
They compare the tree with `GetGroupRoster` (every device that should be in the group) and commit the
difference. Leaves that should not be there are removed, which rotates the keys past anyone removed, and devices
that should be there are added. A revoked device's key packages and Welcomes are dropped at once.

**The log is bounded** to `MaximumLogEpochs` (1000) epochs. A device further behind gets `resync_required` from
`SyncGroup` and rejoins by external commit. It misses the messages in between, which forward-only history means
it would anyway. Another of the person's devices may still hand them over
[directly](../../RaindropClient/docs/device-sync.md).

### Joining

- **Being added.** A member claims one key package per device (`ClaimKeyPackages`), commits the add, and
  submits the commit with its Welcome and the list of recipient devices (at most 100). The server needs that
  list because it cannot read the Welcome. Recipients must be on the roster. Each finds the Welcome with
  `ListWelcomes` (an `e2ee.welcome` event says so) and acknowledges it with `AckWelcomes`.
- **Joining alone.** A device fetches the latest group info (`GetGroupState`), makes an external commit, and
  submits it like any other commit. After any merged commit, a member publishes a group info for the new epoch
  (`PutGroupInfo`). One for any other epoch is refused.

The server cannot check which devices a member's encrypted commit adds. Clients check every added device against
the roster and against the identity key they pinned, and they show members every device that joins. That is what
keeps a malicious member or server from adding one unnoticed.

### Key packages

Each device keeps up to 200 one-time key packages on the server, in uploads of up to 100. It also keeps one
reusable *last resort* package, which is handed out only when the one-time ones run out and is never consumed.
Below 10 left, the owner gets `e2ee.keypackages.low`.

## Recovering a broken group

The server cannot read a commit, so it accepts any well-framed one for the current epoch. That includes one no
member can process: garbage, or a valid commit adding a device whose certificate does not verify. Every member
is then stuck behind it, and nobody can join either. The group info for the next epoch could only come from
whoever made the commit, and an external commit built on the older one loses the epoch forever. Such a group is
replaced and never repaired.

### How a reset works

1. **Attribution.** Every commit is stored with the device whose bound session submitted it
   (`raindrop_mls_commit_devices`). That is the server's own record. A session is bound by the device's
   signature, so a broken commit is attributed to a device whatever the commit itself claims.
2. **Report.** A member that cannot process a logged commit drops its copy of the group (keeping its cached
   messages) and tries once to rejoin from the group info. When that fails too, it calls `ResetGroup` with its
   generation and the SHA-256 of the commit, or of the group info it cannot join from. The server checks that
   the report names the commit it holds at that epoch, or the group info it holds. It cannot check that either
   is really broken, so the report is what makes the reset accountable. A group info behind the epoch can be
   reported only after `E2eeOptions.GroupInfoGrace` (30 s) without a newer one (`group_info_pending`), since a
   committer publishes one right after committing. Channel managers do not have to wait.
3. **One reset per generation.** The reset row's key `(channel_id, generation)` refuses a second reset to the
   same generation. A report for a generation that is already behind changes nothing and answers the current
   one, so members who found the same broken commit end up in one new generation. The reset and the dropping of
   the old generation's group, log and Welcomes are one transaction. Group creation, resets, commits and group
   infos are serialised per channel, so none is checked against one generation and stored in another.
   `e2ee.group.reset` tells the group's audience.
4. **Rebuild.** For `E2eeOptions.GroupCreatorReservation` (30 s) only the device that reset may create the new
   generation's group (`group_reserved` for anybody else), so nobody can race it to that group's first state.
   Everybody else joins, by Welcome when the creator adds them or by external commit, and every device validates
   every member, exactly as for any group. Commits, group infos and encrypted messages for an older
   generation's group id are `wrong_group`.

### Cooldown, managers and bans

A member may reset one channel's group once per `E2eeOptions.GroupResetCooldown` (a minute, `rate_limited`).

A **channel manager** is someone with `delete_channels` in the channel, which already lets them delete the
channel and its group outright. A manager may:

- reset without a report and without a limit
- read the resets (`ListGroupResets`): who asked, from which device, what they reported and, for a commit, the
  account and device that submitted it
- ban a device, or every device of an account, from the channel's group (`BanFromGroup`)

A banned device leaves the roster, cannot be claimed or welcomed, and is refused every delivery call and
encrypted message for the channel (`not_allowed_in_group`). The manager calls above are the exception, so a
manager who was banned can still lift the ban. An account banned on every device stops receiving the group's
events. Members are told to reconcile, which commits its removal.

### What a reset does not change

The server still cannot read a message or change a group. A new generation is a new MLS group created by a
member, and nothing joins it unvalidated. A reset does not let a member keep anybody out, because every device
on the roster may still join the new generation by itself, and it is recorded with who asked.

A member who keeps breaking the group can still make everybody rejoin, once per break, until a manager bans
them. The server cannot tell a broken commit from a good one, so attribution and bans contain this without
preventing it.

Messages sent in the old generation that a device had not yet decrypted are lost to it, as they would be after
`resync_required`. What it had decrypted stays in its cache.

## API

Every call is authenticated except where marked anonymous. Every opaque blob (certificate, signature, nonce,
offer, approval, MLS message) is protobuf `bytes`, which the server stores and relays as it receives them.

### `DeviceService`

`raindrop.v1.DeviceService`. "Bound" means a session bound to a device.

Devices and sessions:

| RPC | Needs | Purpose |
|---|---|---|
| `RegisterDevice` | bound | `{certificate}` confirms the session's own device. See below |
| `ListDevices` | session | `{user_ids}` (at most 500) returns each user's `identity_key`, active `devices` (`device_id`, `certificate`, `created_at`) and, when the key took another's place, `identity_reset_at` and `identity_reset_reason` |
| `RevokeDevice` | bound, unless revoking this session's own device | `{device_id}` revokes it and ends its sessions |
| `CreateSessionChallenge` | session | returns `{nonce, expires_at}`: 32 bytes, 2 minutes, single use |
| `BindSession` | session | `{device_id, signature}`: Ed25519 by the device key over `"raindrop/session-binding/v1\n" ‖ nonce` |

Vault, authenticator and pairing ([described above](#identity-vault-authenticator-and-pairing)):

| RPC | Needs | Purpose |
|---|---|---|
| `PutIdentityVault` | bound | `{lookup_id, sealed_root, vault}` replaces them; returns `updated_at` |
| `GetIdentityVault` | bound | the caller's own, each field absent when there is none |
| `GetSealedRoot` | anonymous | `{lookup_id}` returns `{sealed_root, vault}` |
| `EnrollAuthenticator` | bound | `{secret, code, backup_codes}` sets or replaces the authenticator |
| `DisableAuthenticator` | bound | removes it |
| `GetAuthenticatorStatus` | session | returns `{enabled, backup_codes_left}` |
| `StartPairing` | anonymous | `{offer}` returns `{pairing_id, take_token, expires_at}` |
| `GetPairingOffer` | bound | `{pairing_id}` returns the offer |
| `ApprovePairing` | bound | `{pairing_id, approval}` |
| `TakePairingApproval` | anonymous | `{pairing_id, take_token}` returns the approval, once it is there |

Recovery ([waits](#recovering-without-the-authenticator) and the
[recovery authority](#the-recovery-authority)):

| RPC | Needs | Purpose |
|---|---|---|
| `PutRecoveryAuthority` | bound | `{authority: {lookup_id, public_key, sealed_key}}`, once per account |
| `RotateRecoveryAuthority` | bound | `{next, signature, authenticator_code?}`: `next` takes the current authority's place, approved by the current words' signature and a code |
| `GetRecoveryAuthorityStatus` | bound | returns the account's authority `lookup_id`, absent when there is none |
| `GetRecoveryAuthority` | anonymous | `{lookup_id}` returns `{user_id, authority}` |
| `GetRecoveryStatus` | bound | the account's running recovery waits: `{device_id, requested_at, eligible_at}` each |
| `CancelRecovery` | bound | cancels every running wait for good; returns `{cancelled}` |

`RegisterDevice` is read-only. It answers the device's summary when the device is active with that certificate,
`device_exists` for a revoked or unknown one, and `identity_mismatch` when the account's identity key is not the
certificate's, or the account has none. Because it never writes, it cannot re-create an identity or a device.

### `DeliveryService`

`raindrop.v1.DeliveryService`. Every call needs a bound session.

| RPC | Purpose |
|---|---|
| `CreateGroup` | `{channel_id, group_info}` starts the channel's group (`group_exists` if it has one) |
| `GetGroupState` | `{channel_id}` returns a `GroupState {epoch, group_info, group_info_epoch}` (`group_not_found` before creation) |
| `SubmitCommit` | `{channel_id, commit, welcome?, welcome_recipients}` returns the new `{epoch}`, or `epoch_conflict` |
| `PutGroupInfo` | `{channel_id, group_info}` publishes the group info for the current epoch |
| `SyncGroup` | `{channel_id, from_epoch}` returns `{epoch, commits: [{epoch, message}], resync_required}` (at most 500 per page) |
| `GetGroupRoster` | `{channel_id}` returns `{devices: [{user_id, device_id}]}`, who should be in the group |
| `UploadKeyPackages` | `{key_packages, last_resort?}` returns `{one_time}` |
| `GetKeyPackageCount` | returns `{one_time}` for this device |
| `ClaimKeyPackages` | `{channel_id, devices}` (at most 100) returns one `{user_id, device_id, key_package}` per device that has one and belongs in the group; others are skipped |
| `ListWelcomes` | Welcomes for this device: `{welcome_id, channel_id, epoch, welcome}` |
| `AckWelcomes` | `{welcome_ids}` forgets processed Welcomes |
| `GetGroupGeneration` | `{channel_id}` returns `{generation}`, the current one, whether or not its group exists yet |
| `ResetGroup` | `{channel_id, generation, reported_epoch, reported_sha256}` starts a new generation; returns `{generation, reset}`. See [Recovering a broken group](#recovering-a-broken-group) |
| `ListGroupResets` | channel managers: `{channel_id}` returns the latest 100 resets, newest first, with who asked and whose commit they reported |
| `BanFromGroup` / `UnbanFromGroup` | channel managers: `{channel_id, user_id, device_id}` (empty device: every device of the account) returns `{changed}` |
| `ListGroupBans` | channel managers: `{channel_id}` returns `{user_id, device_id, banned_by_user_id, banned_at}` each |

A commit, Welcome, group info or key package may be at most `E2eeOptions.MaximumMlsMessageBytes` (256 KiB).

`GroupState` and `SyncGroup` also carry the group's `generation`, and `SyncGroup` takes the caller's: a device in
another generation is answered `resync_required` with the current one. A client that predates generations sends
0, which is every group on a channel that was never reset.

### Error codes

| Area | Codes |
|---|---|
| Certificates and identity | `invalid_certificate`, `certificate_mismatch`, `identity_mismatch` |
| Devices | `device_exists`, `too_many_devices` (10 per user), `device_not_found` |
| Session binding | `device_required`, `no_challenge`, `invalid_signature` |
| Lookups | `too_many_users` |
| Vault and pairing | `invalid_vault`, `vault_not_found`, `invalid_pairing`, `pairing_not_found`, `pairing_busy` |
| Authenticator | `invalid_authenticator` (a secret or backup codes of the wrong shape), `authenticator_required`, `invalid_authenticator_code`, `authenticator_locked` |
| Recovery wait | `recovery_pending`, `recovery_cancelled`, `recovery_not_needed`, `recovery_unavailable`, `too_many_recoveries` |
| Claim code | `invalid_claim` |
| Replacing the identity | `invalid_replacement`, `invalid_rotation`, `authority_exists`, `invalid_authority`, `authority_not_found`, and the authenticator codes above |
| Delivery | `group_exists`, `group_not_found`, `epoch_conflict`, `wrong_group`, `invalid_mls_message`, `invalid_welcome`, `not_allowed_in_group`, `too_many_key_packages`, `too_many_devices`, `channel_not_found` |
| Group recovery | `report_mismatch`, `group_info_pending`, `group_reserved`, `rate_limited`, `missing_permission`, `invalid_payload`, `missing_identifier` |

Some of them need a word more:

- `wrong_group`: another channel's group, or another generation of this one's.
- `not_allowed_in_group`: also a device or account a manager banned from the group.
- `report_mismatch`: the report names no commit in the log and not the group info.
- `group_info_pending`: the group info has not had time to catch up yet.
- `group_reserved`: only the device that reset may create the new generation yet.
- `rate_limited`: this member reset the channel's group a moment ago.
- `missing_permission`: a reset without a report, or a ban, by somebody who is not a channel manager.
- `invalid_payload`: a hash that is not 32 bytes, or a generation that does not exist yet.
- `missing_identifier`: a ban that names no account.

Signing in adds more codes, listed in [Users](users.md#error-codes).

## Events

The types are open strings. The first three go to every connected member.

| Type | Data |
|---|---|
| `e2ee.device.added` | `DeviceEvent(UserId, DeviceId, Certificate)` |
| `e2ee.device.revoked` | `DeviceEvent(UserId, DeviceId, Certificate)` |
| `e2ee.identity.reset` | `IdentityResetEvent(UserId, Reason)`: why the key changed, `claimed` or `recovery_words` |
| `e2ee.recovery.changed` | `RecoveryChangedEvent(Recoveries)`: every running wait, to the account only |
| `e2ee.handshake` | `HandshakeEvent(ChannelId, Epoch, Message)`: an accepted commit, to the group's audience as the policy decides it |
| `e2ee.welcome` | `WelcomeEvent(ChannelId, DeviceId)`, to the recipient only |
| `e2ee.group.reconcile` | `GroupReconcileEvent(ChannelId)`, to the group's audience |
| `e2ee.group.reset` | `GroupResetEvent(ChannelId, Generation)`: the group started a new generation, to the group's audience |
| `e2ee.keypackages.low` | `KeyPackagesLowEvent(DeviceId, Remaining)`, to the owner only |

## Storage

These tables are created like every other (see [Database modules](database-modules.md)). They hold public keys
and opaque blobs, apart from authenticators' secrets. What an erased account loses is
[listed above](#what-a-claim-and-an-erasure-remove). A member who leaves with their data preserved keeps
everything for a return.

The identity layer:

- `raindrop_user_identities(user_id PK, identity_key, updated_at, reset_at, reset_reason)`. The last two say
  when and why the key took another's place. They are null and 0 for a first one, and for any reset before
  migration 0011.
- `raindrop_devices(user_id, device_id, signature_key, certificate, created_at, revoked_at, PK(user_id, device_id))`.
  Revoked rows are kept, so a revoked device id cannot be registered again.
- `raindrop_identity_vaults(user_id PK, lookup_id UNIQUE, sealed_root, vault, updated_at)`
- `raindrop_authenticators(user_id PK, secret, backup_codes, last_step, created_at)`. `backup_codes` holds the
  unused codes' hashes, comma-separated.
- `raindrop_pending_recoveries(user_id, device_id, signature_key, requested_at, eligible_at, cancelled_at, PK(user_id, device_id))`
- `raindrop_recovery_authorities(user_id PK, lookup_id UNIQUE, public_key, sealed_key, created_at)`
- `raindrop_displaced_authenticators(entry_id PK, user_id, secret NULL, backup_codes, last_step, created_at, displaced_at)`.
  A null `secret` means there was none.
- `raindrop_key_backups` still exists but is empty and unused. The per-server key backup is gone, and migration
  `0003_clear_legacy_credentials` emptied it. The table stays because the frozen baseline would create it again.

The delivery service:

- `raindrop_mls_groups(channel_id PK, epoch, group_info, group_info_epoch, updated_at)`: the current
  generation's group. Its generation is read from the resets.
- `raindrop_mls_commits(channel_id, epoch, message, sender_user_id, created_at, PK(channel_id, epoch))`
- `raindrop_mls_commit_devices(channel_id, epoch, device_id, PK(channel_id, epoch))`: the device that submitted
  each commit, written in the same transaction. It is a table of its own so that the log needed no `ALTER`.
- `raindrop_mls_key_packages(package_id PK, user_id, device_id, key_package, last_resort, created_at)`
- `raindrop_mls_welcomes(welcome_id PK, user_id, device_id, channel_id, epoch, welcome, created_at)`
- `raindrop_mls_group_resets(channel_id, generation, reset_at, requested_by_user_id, requested_by_device_id,
  reported_kind, reported_epoch, reported_sha256, sender_user_id, sender_device_id, PK(channel_id, generation))`:
  one row per reset. The key refuses a second reset to the same generation.
- `raindrop_mls_group_bans(channel_id, user_id, device_id, banned_by, banned_at, PK(channel_id, user_id, device_id))`:
  the empty UUID as the device bans every device of the account.

Deleting a channel drops its group, log, Welcomes, resets and bans.

## Seams for plugins

Stores. Each is created by an `IDatabaseDriver` factory whose default refuses, so that a driver written before
the feature still loads:

- `IDeviceStore`, `IIdentityVaultStore`, `IAuthenticatorStore`, `IRecoveryStore` and
  `IIdentityReplacementStore` for identities
- `IMlsGroupStore`, `IKeyPackageStore` and `IWelcomeStore` for the delivery service

Services registered with `TryAdd`, so a plugin can put its own first:

- `IPairingRelay`, for example to hold pairings somewhere shared
- `IE2eeMembershipPolicy`, which decides who belongs in a channel's group

Listeners, registered with `TryAddEnumerable`:

- `IErasureListener` (in `Users/`) is told when an account is erased, by `UserService` on leaving and by
  `RetentionCleanupService` when a preserved account expires. `ErasedMemberCleanup` is the one here: it revokes
  the devices and drops the vault, authenticator and recovery waits, keeping the identity key.
- `IDeviceListener` is told when a device is added or revoked, and when an identity is reset, replaced or
  erased. `AccountSecurityService`, `NotificationCleanup` and the delivery service's
  `GroupMembershipReconciler` use it, the last to drop a revoked device's key packages and Welcomes and to ask
  members to reconcile.

Sessions: `ISessionStore.BindDevice` and `RemoveAllForDevice` have refusing defaults, so an older session store
still loads. `UserSession.DeviceId` is how any service can tell whether its caller is bound.

`E2eeOptions` holds the limits:

- identities: devices per user, challenge lifetime, users per listing, vault size, the pairing limits, the
  anonymous rate limit, the authenticator lockout, the recovery wait, and the lifetimes of claim codes and
  displaced authenticators
- delivery: message size, key packages per device and per upload, low watermark, Welcome recipients, log
  length, sync page size
- group recovery: `GroupResetCooldown`, `GroupCreatorReservation`, `GroupInfoGrace`

Ed25519 comes from BouncyCastle, because .NET has no built-in Ed25519. It is wrapped in
[`Security/Ed25519Signatures`](../RaindropServer/Security/Ed25519Signatures.cs), the only server file that
references it.
