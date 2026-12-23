# End-to-end encryption: identities, devices and the delivery service

Raindrop's end-to-end encryption uses MLS (RFC 9420), run entirely on clients by the Rust core in
[`RaindropCrypto/`](../../RaindropCrypto/docs/README.md). The server never holds a private key. This
page covers what the server *does* hold and do:

- **The identity layer:** users' public identity keys, their devices, which session runs on which
  device, the identity vault and authenticator, and the relay for pairing a new device.
- **The MLS delivery service:** ordering, storing and fanning out the traffic of each channel's MLS
  group, none of which it can read. See [The delivery service](#the-delivery-service) below.

**Status:**

| Part | State |
|---|---|
| Identity layer | Implemented (this page) |
| MLS delivery service | Implemented (this page) |
| Encrypted text messages | Implemented — see [Messages](messages.md#end-to-end-encryption) |
| Encrypted message updates (edits, reactions) | Implemented — see [Messages](messages.md#edits-reactions-and-replies) |
| Encrypted voice | Implemented — see [Voice](voice.md#end-to-end-encrypted-calls) |
| Encrypted camera video | Implemented, on the same key — see [Voice](voice.md#camera-video) |
| Encrypted screen sharing | Implemented, on the same key — see [Voice](voice.md#screen-sharing) |

A call's camera video and screen shares are encrypted with the **same** key as its voice: one
exported secret (`raindrop/voice/v1`) per call per epoch, in one key slot, covering every track — a
shared window's sound included. There is no second label for video, and there could not usefully be
one — LiveKit's shared-key provider holds one key per ring slot for the whole room, and moving a
participant to a new slot moves their microphone, camera and share together. So neither camera video
nor screen sharing needed any change here.

What stays visible to the server is metadata: who talks in which channel and call, when, whether a
camera is on, whether they are sharing a screen or a window and whether it has sound, and roughly how
much. **Files** are encrypted too, each under a key of its own that travels inside the message
(see [Attachments](attachments.md)); the server additionally learns a file's declared extension and its
exact size, which is what the owner's attachment rules are enforced on. A message carrying files is
attested under `raindrop/message-attestation/v2`, which also binds each file's id and ciphertext hash
([Messages](messages.md#reporting-an-encrypted-message)).

Code: [`RaindropServer/E2ee/`](../RaindropServer/E2ee); on the wire `raindrop.v1.DeviceService` and
`raindrop.v1.DeliveryService` ([`devices.proto`](../../RaindropProto/raindrop/v1/devices.proto),
[`delivery.proto`](../../RaindropProto/raindrop/v1/delivery.proto)), served by
[`E2eeServices.cs`](../RaindropServer.Grpc/Services/E2eeServices.cs). Capabilities in `GetServerInfo`:
`e2ee.devices.v1` (identities), `e2ee.delivery.v1` (the delivery service), `e2ee.group-reset.v1` (group
generations: a broken group is [replaced](#recovering-a-broken-group), and every commit is attributed to
its device), `e2ee.voice.v1` (calls are end-to-end encrypted, so clients refuse to join one they cannot
encrypt) and `identity.replacement.v1` (a person can [replace their identity](#replacing-the-identity)
with their recovery words).

## The model

- **One identity key per user** (Ed25519). The private half is derived from the person's root secret
  on their devices and is never stored. The server stores the public half so other users can fetch it, and
  clients pin it (trust on first use, with safety numbers to verify).
- **One device record per device.** A device has its own Ed25519 MLS signature key and a
  **certificate** in which the identity key binds that key to `(user id, device id)`. The format is in
  [`DeviceCertificate`](../RaindropServer/E2ee/DeviceCertificate.cs), and the same bytes go into the
  device's MLS credential.
- **The first device a user signs in with establishes their identity key.** After that, a certificate
  signed by any other key is refused with `identity_mismatch`.
- **A device key opens a session, already bound to that device.** There are no passwords: a device
  signs a one-time challenge in `CompleteAuth` ([signing in](users.md#signing-in-with-a-device-key)).
  Changing what the account's encryption depends on (revoking another device, approving a pairing)
  needs a bound session, and so does leaving the server. `RegisterDevice` only re-confirms the session's
  own device (`certificate_mismatch` for any other certificate): a new device always comes in through
  `CompleteAuth`, where the authenticator is asked for, so a session cannot be used to add one without it.

The server's checks are **defence in depth, not the guarantee**. Clients verify every certificate and
identity key themselves against what they pinned, so a server that lies about keys is caught by the
clients, not trusted.

## What the server can and cannot do

| It can | It cannot |
|---|---|
| Refuse to store or deliver things (denial of service) | Sign as a user or read what they encrypt |
| See who has how many devices, and when they were added | Add a device to a user whose identity key is pinned: it cannot produce the certificate |
| Let a **new identity take an account over** with a claim code its owner issued (`reclaim`) | Do it quietly, or read what the old identity could: the same reset, the same event, and old history stays sealed |
| Hold a person's **recovery authority** and check a replacement of their identity against it | Open what is sealed in it, or approve a replacement itself: only the recovery words can sign one |

## Identity vault, authenticator and pairing

`E2ee/AccountSecurityService`, served by `DeviceService`. These go with
[signing in with a device key](users.md#signing-in-with-a-device-key), and the client uses all of them
([its identity doc](../../RaindropClient/docs/identity.md)).

**Vault.** A person's root secret sealed under their recovery key, and their vault (server list, device
names, pinned identities) sealed under the root — both produced by the Rust core
(`RaindropCrypto/docs/root-identity.md`) and opaque here. `PutIdentityVault` and `GetIdentityVault` need a
bound session. `GetSealedRoot(lookup_id)` is **anonymous**: it is what a device holding only the recovery
words calls first. It returns the vault beside the sealed root — the vault opens only with the root — so
that device learns every server the person is on at once, before it can sign in to any. The lookup id is 128 bits derived from the recovery key and this server's identity key
(32 lower-case hex characters), unique per server, and what comes back opens only with that key. A lookup
id already in use by another account is refused (`invalid_vault`). Limits: sealed root 256 bytes, vault
`E2eeOptions.MaximumVaultBytes` (256 KiB).

<a id="member-profiles"></a>**Member profiles.** A member's picture and "about" line (`MemberService.SetProfile`, see
[Members](members.md#profiles)) are sealed on the device in RaindropCrypto's `RDPF` format
(`RaindropCrypto/docs/wire-contracts.md#member-profile`) and opaque here: the server only checks the size (64 KiB).
The key is derived from the root secret and this server's identity key (context
`raindrop/root/profile-key/v1\n`), and reaches other members inside encrypted messages as
`MessagePayload.profile_key`, which the server never sees.

**Authenticator.** The recovery words are enough to derive an account's identity key, and so to certify a
new device. An authenticator (RFC 6238 TOTP: SHA-1, 30 s, six digits — `Security/Totp.cs`) is the second
thing a device **new to the account** must present in `CompleteAuth`, so leaked words are not, alone, the
account.

- A registered device never needs a code; neither does the first device of a new account.
- The code is only checked after the device's certificate proved it holds the account's identity key, so
  nobody else can try a code or learn that an account has an authenticator.
- A code is good once: the 30-second step it belongs to must be newer than the last accepted
  (`IAuthenticatorStore.TryAdvanceStepAsync`, one atomic statement). One step either side of now is accepted.
- Five wrong codes (`MaximumAuthenticatorFailures`) lock adding devices for the rest of fifteen minutes
  (`AuthenticatorLockout`), counted in memory per account — even the right code is then `authenticator_locked`.
- `EnrollAuthenticator` needs a bound session and a current code from the **new** secret, not the old: any
  device still paired replaces a lost authenticator. `DisableAuthenticator` needs a bound session.
- Up to ten one-time **backup codes** may be enrolled (8–32 letters and digits; case, spaces and hyphens
  forgiven). They are stored as SHA-256 over the account and the code, and each stands in for a code once.
- The secret is the one thing in this area the server can read — it has to, to check a code. The client
  keeps it out of the vault and hands it to a newly paired device over the pairing channel only, which is
  why pairing needs no code typed: the new device computes one.

### Recovering without the authenticator

Someone who has the recovery words but lost every device, the authenticator and its backup codes would
otherwise be shut out. `UserService.RequestRecovery` (**anonymous**, rate-limited) lets such a device ask to
be let in **after a wait**, `E2eeOptions.RecoveryWait` (`users.recoveryWaitDays`, a week by default):

- It is proven exactly like `CompleteAuth` (`DeviceAuthService.ProveAsync`): a `BeginAuth` nonce signed by the
  device, and a certificate from the account's identity key (`identity_mismatch` otherwise). So only someone
  holding the identity — the words, in practice — can start one.
- The wait is stored per device (`IRecoveryStore`, `raindrop_pending_recoveries`) with the device key that
  proved it. Asking again answers with the same wait; the clock never restarts. At most
  `MaximumPendingRecoveries` (5) run on one account (`too_many_recoveries`).
- The account is told at once: `e2ee.recovery.changed`, to the account only, carries every running wait.
  Any bound session of the account reads them (`DeviceService.GetRecoveryStatus`) and can cancel them all
  (`CancelRecovery`). **A cancelled wait is kept**, so the device it named is never let in by it
  (`recovery_cancelled`) — only by a code, like any other device.
- `CompleteAuth` with no code then answers `recovery_pending` until `eligible_at`, and after it lets the
  device in — the same device id and key only. The wait is forgotten once the device is registered
  (`OnDeviceAddedAsync`), whether it waited or gave a code after all, so a registration refused for
  another reason (`too_many_devices`) does not cost the person another week.
- `recovery_not_needed`: the account has no authenticator, or the device is already on it.
  `recovery_unavailable`: the server's wait is zero, so nobody gets in without a code.

What it changes: leaked words are still not, alone, the account **while the owner has a device to say no
with**. Someone who has the words and the owner's every device gone gets in after the wait — which is
also exactly the person this is for. A server owner who would rather nobody could sets the wait to zero.

### Reclaiming an account

The last resort, for someone who lost every device and the recovery words, so nothing of
theirs can prove the account is theirs. The server's owner, satisfied it is really them, runs
`reclaim <username>` in the console ([`AccountClaimService`](../RaindropServer/E2ee/AccountClaimService.cs)):

- It prints a **claim code**, `RDC1-<user id>-<32 hex>`: single use, `E2eeOptions.ClaimLifetime` (a day),
  kept hashed in memory, one per account (a new one replaces the old; a restart forgets them). The
  account must be active or have left with its data preserved. **Nothing changes until it is redeemed.**
- The person's new identity redeems it in `CompleteAuth` (`claim_code`): a device certifying itself
  for that account id with the new identity key (the client's `create_identity_from_root_for`), proven
  like any sign-in. The code is spent first (`invalid_claim` for a wrong, spent, lapsed or other
  account's code, or a device already on the account); then `DeviceService.ResetIdentityForClaimAsync`
  resets the old identity — devices revoked and their sessions ended, identity key,
  vault, authenticator and recovery waits dropped, `e2ee.identity.reset` to every member —
  the certificate becomes the account's identity, and the session opens.
- The account keeps its id, username, roles and authorship. Encrypted history from before stays
  unreadable to the new identity, as forward-only history means it would.

It gives the owner nothing they lacked — they can rewrite the database — but makes doing so visible
rather than a hand-edited row.

The [owner dashboard](dashboard.md#recovering-an-account) issues the same code from a browser, by
username or account id, after showing the account so the owner can be sure it is the right one.
Outstanding codes can be listed (`AccountClaimService.ListPending`: who, issued, expiry — never the code)
and withdrawn (`Cancel`), from the dashboard or with `reclaims` / `reclaim-cancel <user>` in the console.

### Replacing the identity

For a person whose paired device was stolen **while unlocked**. Every paired device holds the root secret,
the recovery seed and the authenticator's secret, so the thief can prove all of that, but not the 24 words
or the backup codes. The person types their old words (and a code, if the account has an authenticator) on
a device of their own and gets a new root on the server, keeping the account's id, username, roles and
authorship. The thief's devices and sessions are shut out. The client side is in
[its identity doc](../../RaindropClient/docs/identity.md); the key and the signature are
RaindropCrypto's ([Wire contracts](../../RaindropCrypto/docs/wire-contracts.md#recovery-authority-and-identity-replacement-signature)).
Code: `E2ee/IdentityReplacement.cs`, `E2ee/AccountGate.cs`, `DeviceAuthService.ReplaceIdentityAsync` and
`AccountSecurityService`. Advertised as `identity.replacement.v1`.

- **The recovery authority** is an Ed25519 public key, the private half sealed so only the words open it
  (opaque here, at most 256 bytes) and a lookup id (32 lower-case hex characters, unrelated to the vault's).
  One per account (`raindrop_recovery_authorities`). `PutRecoveryAuthority` needs a bound session and works
  **once**: a thief's device has a bound session too, so afterwards only a rotation, a replacement or a
  claim code changes it (`authority_exists`, also when the lookup id is taken; `invalid_authority` for one not of that shape).
  `GetRecoveryAuthorityStatus` (bound) says whether there is one. `GetRecoveryAuthority(lookup_id)` is
  **anonymous**, throttled like `GetSealedRoot`, and what a device holding only the words calls: it returns
  the account id and the authority, or `authority_not_found`.
  `RotateRecoveryAuthority` (bound) puts the authority for new words in the current one's place, so the old
  words cannot replace the identity any more. It takes the same proof as a replacement: the current words'
  signature over `RecoveryAuthority.RotationBytes` (`invalid_rotation` when there is no authority or the
  signature is not its), then an authenticator code on the same terms (30-day displaced rule, same lockout).
  `invalid_authority` for a next one not of that shape, `authority_exists` when its lookup id is taken. The
  swap is `TryRotateAuthorityAsync`, which only replaces the authority whose key signed.
- **The replacement** is `CompleteAuth` with `identity_replacement` (not together with `claim_code`): the
  new device certifies itself with the **new** identity key for the account's id, and the authority's
  signature covers the server's key, the account, the nonce, the certificate and the next authority
  ([format](../../RaindropCrypto/docs/wire-contracts.md#recovery-authority-and-identity-replacement-signature)).
  The `next` authority is sealed for the person's new words. A bad signature, no authority, the same
  identity key as the current one, a device already on the account and an account that is neither active nor
  left with its data preserved are all the same `invalid_replacement`, so a caller learns nothing.
- **Once the swap commits, the caller cannot undo it.** The swap runs with no cancellation token, and
  everything after it (ending sessions, per-device clean-up, the `identity_reset` event, opening the new
  session) ignores the caller's token too, so hanging up cannot leave the old identity signed in. All the
  account's sessions end before the first clean-up step, a failing listener is reported and stepped over,
  and a swap that throws ends all the account's sessions too, since it may have committed. Redeeming a
  claim code works the same from the moment the code is spent.
- **The code.** Only after the signature is good, so only somebody with the words gets to try one. When
  the account has an authenticator, `authenticator_code` is needed (`authenticator_required`,
  `invalid_authenticator_code`, `authenticator_locked`): the current authenticator or a backup code, or
  those of one the account **displaced** in the last `E2eeOptions.DisplacedAuthenticatorLifetime` (30 days),
  because a thief can change the authenticator. Enrolling or disabling one keeps what it replaces,
  *including that there was none*, in `raindrop_displaced_authenticators`, and only the oldest five are kept
  (`MaximumDisplaced`), so changing it over and over cannot push the owner's out. Where none was set in
  those 30 days, the words alone suffice. The code is checked and **not spent** (the swap drops every
  authenticator it could be from). Its TOTP step need not be later than the last one used: a stolen device
  holds the secret and can spend every step by trying to add a device, so the owner's code must still count.
  The nonce and the words' signature already make the request good only once. Wrong codes
  are counted apart from those for adding a device, with the same limits, so a thief cannot lock the
  owner out of replacing by failing at the other.
- **The swap** is one transaction (`IIdentityReplacementStore.TrySwapAsync`): the new authority, but only
  while the one that approved is still in place (of two replacements approved by one authority, one finds
  it gone); the identity key, with `reset_at` and the reason; every old device revoked and the new one
  added; and the vault, authenticator, recovery waits and displaced authenticators dropped. A lookup id
  or device id already taken refuses it as `invalid_replacement`, changing nothing. The new identity is
  then announced (`e2ee.identity.reset` with the reason `recovery_words`, then `e2ee.device.added`), the
  old devices' sessions end, and their key packages and push targets go. The person writes a new vault
  and authenticator afterwards.
- **One change at a time.** `AccountGate` is a per-account lock (64 shared slots) around signing a device
  in, replacing the identity and every write that guards the account (vault, authenticator, authority), and
  those writes first check the session's device is still active. A request a thief's device sent just
  before the swap therefore cannot land just after and put it, or its authenticator, back.
- **Contacts** see the change as a changed key, which they decide on themselves. `ListDevices` and
  the event carry when and why the key changed (`claimed` or `recovery_words`) as the server's word: a reason
  to compare safety numbers, never proof.

**Limits.** What the thief's device already holds stays readable. Until an account has an authority, a
device holding it could set one first; the client sets one at once when it first reaches a server with
the capability. The thief can leave the server or erase the account before being shut out; erasing does not take the authority. A claim code
(`reclaim`) still resets everything, authority included, and is the way when the words are lost.

**Pairing relay.** `IPairingRelay` (in memory). A device with no account anywhere calls `StartPairing`
(**anonymous**, offer ≤ 1 KiB) and gets a pairing id for its pairing code plus a 256-bit take token. A
paired device (bound session) calls `GetPairingOffer` and `ApprovePairing` (approval ≤ 512 KiB); the new
device polls `TakePairingApproval` (**anonymous**, needs the token), which hands the approval over once.
Pairings last `PairingLifetime` (5 min) and at most `MaximumOpenPairings` (1000) are open. Everything
carried is opaque: the pairing code commits to the offer, the approval is sealed to the new device. Any
member who guessed a pairing id could at worst stop that pairing completing.

**Rate limit.** `Security/RequestThrottle`: `BeginAuth`, `CompleteAuth`, `RequestRecovery`, `GetSealedRoot`,
`GetRecoveryAuthority`, `StartPairing`, `CheckUsername` and `GetUserStatus` share one limit of
`AnonymousRequestsPerMinute` (60) per remote address, a fixed one-minute window in memory; beyond it,
`rate_limited` (`RESOURCE_EXHAUSTED`) with a `google.rpc.RetryInfo` giving the time left in the window. `TakePairingApproval` is polled and is not counted.
Everybody behind one address shares the limit. An IPv6 caller is counted by its /64, and an IPv4-mapped
IPv6 address as the IPv4 one (`Security/CallerAddress`, also used by the dashboard's sign-in limit).

An account claimed by a new identity loses its devices, vault, authenticator, recovery waits, recovery
authority and displaced authenticators (`OnIdentityResetAsync`). An **erased** account loses its devices,
vault, authenticator and recovery waits (`IDeviceListener.OnErasedAsync`, which by default is a reset) but
keeps what is bound to its public identity key: the key itself, the recovery authority (a random public key,
a sealed blob and a lookup id) and, for 30 days, its displaced authenticators. The account's id can come
back only with that identity, so nobody else can take it over along with the roles and messages tied to it,
and a thief who erases the account and registers the id again with the old identity key cannot take the
owner's recovery words away: `PutRecoveryAuthority` still answers `authority_exists`, and the owner's words
(with the code of the authenticator the erasure displaced, like one that is changed) replace the identity on
the re-registered account. While the account is still erased, a replacement is `invalid_replacement` and
`GetRecoveryAuthority` answers `authority_not_found`, as for any non-active account.
`AccountSecurityService.OnErasedAsync` runs under `AccountGate`. Nothing else deletes these rows: a claim is
the only path that drops the identity key, and the user row is never deleted, only turned into a tombstone.

Not built: telling a person's connected devices that a pairing is waiting (they open it from settings and
type or scan the code), and device names on the server — names are meant to live in the vault, where only
the person's own devices read them.

## API

All authenticated except where marked anonymous. Every opaque blob (certificate, signature, nonce, offer, approval, MLS
message) is protobuf `bytes`; the server stores and relays them as it receives them.

`raindrop.v1.DeviceService`:

| RPC | Needs | Purpose |
|---|---|---|
| `RegisterDevice` | bound | `{certificate}` of the session's own device; read-only: answers the device's summary when it is active with that certificate, `device_exists` for a revoked or unknown one, `identity_mismatch` when the account's identity key is not the certificate's (or the account has none). Never writes, so it cannot re-create an identity or a device. |
| `ListDevices` | session | `{user_ids}` (≤ 500) returns each user's `identity_key`, active `devices` (`device_id`, `certificate`, `created_at`) and, when the key took another's place, `identity_reset_at` and `identity_reset_reason` |
| `RevokeDevice` | bound, unless revoking this session's own device | `{device_id}` revokes it and ends its sessions |
| `CreateSessionChallenge` | session | returns `{nonce, expires_at}`: 32 bytes, 2 minutes, single use |
| `BindSession` | session | `{device_id, signature}`: Ed25519 by the device key over `"raindrop/session-binding/v1\n" ‖ nonce` |
| `PutRecoveryAuthority` | bound | `{authority: {lookup_id, public_key, sealed_key}}`, once per account. See [Replacing the identity](#replacing-the-identity) |
| `RotateRecoveryAuthority` | bound | `{next, signature, authenticator_code?}`: `next` takes the current authority's place, approved by the current words' signature and a code. See [Replacing the identity](#replacing-the-identity) |
| `GetRecoveryAuthorityStatus` | bound | returns the account's authority `lookup_id`, absent when there is none |
| `GetRecoveryAuthority` | anonymous | `{lookup_id}` returns `{user_id, authority}` |
| `GetRecoveryStatus` | bound | the account's running recovery waits: `{device_id, requested_at, eligible_at}` each |
| `CancelRecovery` | bound | cancels every running wait for good; returns `{cancelled}` |

**The delivery service**, `raindrop.v1.DeliveryService`. All need a bound session.

| RPC | Purpose |
|---|---|
| `CreateGroup` | `{channel_id, group_info}` starts the channel's group (`group_exists` if it has one) |
| `GetGroupState` | `{channel_id}` returns a `GroupState {epoch, group_info, group_info_epoch}` (`group_not_found` before creation) |
| `SubmitCommit` | `{channel_id, commit, welcome?, welcome_recipients}` returns the new `{epoch}`, or `epoch_conflict` |
| `PutGroupInfo` | `{channel_id, group_info}` publishes the group info for the current epoch |
| `SyncGroup` | `{channel_id, from_epoch}` returns `{epoch, commits: [{epoch, message}], resync_required}` (≤ 500 per page) |
| `GetGroupRoster` | `{channel_id}` returns `{devices: [{user_id, device_id}]}`, who should be in the group |
| `UploadKeyPackages` | `{key_packages, last_resort?}` returns `{one_time}` |
| `GetKeyPackageCount` | returns `{one_time}` for this device |
| `ClaimKeyPackages` | `{channel_id, devices}` returns one `{user_id, device_id, key_package}` per device that has one and belongs in the group; others are skipped |
| `ListWelcomes` | Welcomes for this device: `{welcome_id, channel_id, epoch, welcome}` |
| `AckWelcomes` | `{welcome_ids}` forgets processed Welcomes |
| `GetGroupGeneration` | `{channel_id}` returns `{generation}`, the current one, whether or not its group exists yet |
| `ResetGroup` | `{channel_id, generation, reported_epoch, reported_sha256}` starts a new generation; returns `{generation, reset}`. See [Recovering a broken group](#recovering-a-broken-group) |
| `ListGroupResets` | channel managers: `{channel_id}` returns every reset, newest first, with who asked and whose commit they reported |
| `BanFromGroup` / `UnbanFromGroup` | channel managers: `{channel_id, user_id, device_id}` (empty device: every device of the account) returns `{changed}` |
| `ListGroupBans` | channel managers: `{channel_id}` returns `{user_id, device_id, banned_by_user_id, banned_at}` each |

`GroupState` and `SyncGroup` also carry the group's `generation`, and `SyncGroup` takes the caller's: a
device in another generation is answered `resync_required` with the current one. A client that predates
generations sends 0, which is every group on a channel that was never reset.

**Error codes:**
- certificates and identity: `invalid_certificate`, `certificate_mismatch`, `identity_mismatch`
- devices: `device_exists`, `too_many_devices` (10 per user), `device_not_found`
- replacing the identity: `invalid_replacement`, `authenticator_required`, `invalid_authenticator_code`,
  `authenticator_locked`, `authority_exists`, `invalid_authority`, `authority_not_found`
- session binding: `device_required`, `no_challenge`, `invalid_signature`
- lookups and payloads: `too_many_users`
- delivery: `group_exists`, `group_not_found`, `epoch_conflict`, `wrong_group` (another channel's group,
  or another generation of this one's), `invalid_mls_message`, `invalid_welcome`, `not_allowed_in_group`
  (also: a device or account a manager banned from the group), `too_many_key_packages`, `too_many_devices`,
  `channel_not_found`
- group recovery: `report_mismatch` (the report names no commit in the log and not the group info),
  `group_info_pending` (the group info has not had time to catch up yet), `group_reserved` (only the device
  that reset may create the new generation yet), `rate_limited` (this member reset the channel's group a
  moment ago), `missing_permission` (a reset without a report, or a ban, by somebody who is not a channel
  manager), `invalid_payload` (a hash that is not 32 bytes, or a generation that does not exist yet)

## Events

Open-string types. The first three go to every connected member:

| Type | Data |
|---|---|
| `e2ee.device.added` | `DeviceEvent(UserId, DeviceId, Certificate)` |
| `e2ee.device.revoked` | `DeviceEvent(UserId, DeviceId, Certificate)` |
| `e2ee.identity.reset` | `IdentityResetEvent(UserId, Reason)`: why the key changed, `claimed` or `recovery_words` |
| `e2ee.recovery.changed` | `RecoveryChangedEvent(Recoveries)`: every running wait, to the account only |
| `e2ee.handshake` | `HandshakeEvent(ChannelId, Epoch, Message)`: an accepted commit. Sent to the group's policy audience, not to everyone. |
| `e2ee.welcome` | `WelcomeEvent(ChannelId, DeviceId)`, to the recipient only |
| `e2ee.group.reconcile` | `GroupReconcileEvent(ChannelId)`, to the group's audience |
| `e2ee.group.reset` | `GroupResetEvent(ChannelId, Generation)`: the group started a new generation, to the group's audience |
| `e2ee.keypackages.low` | `KeyPackagesLowEvent(DeviceId, Remaining)`, to the owner only |

## Storage

These tables, created like every other (see [Database modules](database-modules.md)):

- `raindrop_user_identities(user_id PK, identity_key, updated_at, reset_at, reset_reason)` — the last two say
  when and why the key took another's place (null and 0 for a first one, and for any reset before
  migration 0011)
- `raindrop_devices(user_id, device_id, signature_key, certificate, created_at, revoked_at, PK(user_id, device_id))`.
  Revoked rows are kept, so a revoked device id cannot be registered again.
- `raindrop_key_backups` still exists but is empty and unused: the per-server key backup is gone, and
  migration `0003_clear_legacy_credentials` emptied it. (The frozen baseline would create the table again.)
- `raindrop_identity_vaults(user_id PK, lookup_id UNIQUE, sealed_root, vault, updated_at)`
- `raindrop_authenticators(user_id PK, secret, backup_codes, last_step, created_at)` — `backup_codes` is the
  unused codes' hashes, comma-separated
- `raindrop_pending_recoveries(user_id, device_id, signature_key, requested_at, eligible_at, cancelled_at, PK(user_id, device_id))`
- `raindrop_recovery_authorities(user_id PK, lookup_id UNIQUE, public_key, sealed_key, created_at)`
- `raindrop_displaced_authenticators(entry_id PK, user_id, secret NULL, backup_codes, last_step, created_at, displaced_at)` —
  a null `secret` is "there was none"

The delivery service adds these:

- `raindrop_mls_groups(channel_id PK, epoch, group_info, group_info_epoch, updated_at)` — the current
  generation's group; its generation is read from the resets
- `raindrop_mls_commits(channel_id, epoch, message, sender_user_id, created_at, PK(channel_id, epoch))`
- `raindrop_mls_commit_devices(channel_id, epoch, device_id, PK(channel_id, epoch))` — the device that
  submitted each commit, written in the same transaction (a table of its own, so the log needed no `ALTER`)
- `raindrop_mls_key_packages(package_id PK, user_id, device_id, key_package, last_resort, created_at)`
- `raindrop_mls_welcomes(welcome_id PK, user_id, device_id, channel_id, epoch, welcome, created_at)`
- `raindrop_mls_group_resets(channel_id, generation, reset_at, requested_by_user_id, requested_by_device_id,
  reported_kind, reported_epoch, reported_sha256, sender_user_id, sender_device_id, PK(channel_id, generation))`
  — one row per reset; the key refuses a second reset to the same generation
- `raindrop_mls_group_bans(channel_id, user_id, device_id, banned_by, banned_at, PK(channel_id, user_id, device_id))`
  — the empty UUID as the device bans every device of the account

Deleting a channel drops its group, log, Welcomes, resets and bans.

Only public keys and opaque blobs are stored. A member whose account is **erased** has all three
cleared (`ErasedMemberCleanup`). A member who leaves with their data preserved keeps them for a
return.

## The delivery service

[`MlsDeliveryService`](../RaindropServer/E2ee/MlsDeliveryService.cs). Every channel has at most one MLS
group at a time, named by the channel and its **generation**: the group id is the channel UUID as 16
big-endian bytes for generation 0 (every group that was never reset), and those 16 bytes followed by the
generation as 8 big-endian bytes for any later one (`MlsFraming.GroupIdFor`; the client's
`groupIdForChannel` builds the same bytes). The server is never a member of any group.

### What it can see

[`MlsFraming`](../RaindropServer/E2ee/MlsFraming.cs) reads only the cleartext MLS envelope:
- the wire format
- for group messages: the group id, the epoch, the content type (application, proposal or commit)
  and, for public messages only, the sender type
- for a group info: the group id and epoch

Everything else is opaque bytes. Key packages, Welcomes and group infos must be RFC 9420 `MLSMessage`s,
so a key package is wrapped with wire format `key_package`, not bare.

### The rules

- **One commit per epoch.** A commit is accepted only if it was made in the group's current epoch.
  Accepting it advances the epoch and appends it to the log in one transaction. The log's key
  `(channel_id, epoch)` makes the database itself refuse a second commit for an epoch. The loser gets
  `409 epoch_conflict`: it discards its pending commit, syncs, processes the winner, and retries if the
  change is still needed. So every member sees the same epochs and a group cannot fork. When a submit
  fails in a way that does not say whether the server took the commit (a timeout, a dropped
  connection), the client does not discard it: it keeps it pending and settles it by syncing. The
  server must therefore relay commit bytes exactly as stored, because clients match their own commit's
  echo by the SHA-256 of its bytes.
- **Only devices take part.** Every call needs a session [bound to a device](#the-model), so nothing
  short of a device's key can read a group's commits or claim anybody's key packages. A revoked device is refused even
  if a session of it somehow survived.
- **Access is the membership policy's.** [`IE2eeMembershipPolicy`](../RaindropServer/E2ee/IE2eeMembershipPolicy.cs)
  decides who belongs in a channel's group. By default that is everyone with `view_channel`, plus
  `connect` for a voice channel. For a [direct channel](channels.md#direct-messages) it is only its two
  members, whatever roles anybody holds, the owner included. The policy is consulted:
  - on every request (anybody else gets `channel_not_found`, as elsewhere)
  - for every fan-out
  - for every Welcome delivered
  - for every device claimed or welcomed

  Somebody who loses access stops receiving the group's traffic **immediately**. A member a moderator
  [kicked or banned](members.md#removing-members-kick-and-ban) is not active, so the roster leaves them out
  and the policy grants them nothing: `member.left` triggers a reconcile, and the members commit them out of
  every channel's group, with no per-channel `BanFromGroup` needed.
- **Removal is the members' job.** The server cannot change a group. When roles, memberships or
  devices change, or a member joins or leaves, `GroupMembershipReconciler` sends
  `e2ee.group.reconcile` to every group's members. They compare the tree with `groups/roster` (every
  device that should be in the group) and commit the difference:
  - removing leaves that should not be there, which rotates the keys past anyone removed
  - adding devices that should be there

  A revoked device's key packages and Welcomes are dropped at once.
- **The log is bounded** to `MaximumLogEpochs` (1000) epochs. A device further behind gets
  `resyncRequired` from `groups/sync` and rejoins by external commit, missing the messages in between,
  which forward-only history means it would anyway (another of the person's devices may still hand them over,
  [directly](../../RaindropClient/docs/device-sync.md)).

### Joining

- **Being added.** A member claims one key package per device (`keypackages/claim`), commits the add,
  and submits the commit with its Welcome and the list of recipient devices. The server needs that
  list because it cannot read the Welcome. Recipients must be on the roster; each finds the Welcome at
  `welcomes` (an `e2ee.welcome` event says so) and acknowledges it.
- **Joining alone.** A device fetches the latest group info (`groups/state`), makes an external commit,
  and submits it like any other commit. After any merged commit, a member publishes a group info for
  the new epoch (`groups/info`); one for any other epoch is refused.

**What the server cannot check:** which devices a member's (encrypted) commit adds. Clients check
every added device against the roster and against the identity key they pinned. That, and showing
members every device that joins, is what keeps a malicious member or server from adding one unnoticed.

### Recovering a broken group

The server cannot read a commit, so it accepts any well-framed one for the current epoch — including one no
member can process: garbage, or a valid commit adding a device whose certificate does not verify. Every
member is then stuck behind it, and nobody can join either: the group info for the next epoch could only
come from whoever made the commit, and an external commit built on the older one loses the epoch forever.
Such a group is **replaced, not repaired**:

1. **Attribution.** Every commit is stored with the device whose bound session submitted it
   (`raindrop_mls_commit_devices`). That is the server's own record — a session is bound by the device's
   signature — so a broken commit is attributed to a device, not to whatever the commit claims.
2. **Report.** A member that cannot process a logged commit drops its copy (keeping its cached messages),
   tries once to rejoin from the group info, and when that fails too calls `ResetGroup` with its
   generation and the SHA-256 of the commit (or of the group info it cannot join from). The server checks
   the report names the commit it holds at that epoch, or the group info it holds — it cannot check that
   either is really broken, so the report is what makes the reset accountable. A group info behind the
   epoch can only be reported after `E2eeOptions.GroupInfoGrace` (30 s) without a newer one
   (`group_info_pending`), since a committer publishes one right after committing.
3. **One reset per generation.** The reset row's key `(channel_id, generation)` refuses a second reset
   to the same generation, and a report for a generation that is already behind changes nothing and
   answers the current one — so members who found the same broken commit end up in one new generation.
   The reset and the dropping of the old generation's group, log and Welcomes are one transaction; group
   creation, resets, commits and group infos are serialised per channel, so none is checked against one
   generation and stored in another. `e2ee.group.reset` tells the group's audience.
4. **Rebuild.** For `E2eeOptions.GroupCreatorReservation` (30 s) only the device that reset may create
   the new generation's group (`group_reserved` for anybody else), so nobody can race it to that group's
   first state. Everybody else joins it — by Welcome when the creator adds them, or by external commit —
   and every member is validated by every device, exactly as for any group. Commits, group infos and
   encrypted messages for an older generation's group id are `wrong_group`.

**Limits.** A member may reset one channel's group once per `E2eeOptions.GroupResetCooldown` (a minute,
`rate_limited`). A **channel manager** — `delete_channels` in the channel, which already lets them delete
the channel and its group outright — may reset without a report and without a limit, read the resets
(`ListGroupResets`: who asked, from which device, what they reported, and for a commit the account and
device that submitted it), and **ban** a device, or every device of an account, from the channel's group
(`BanFromGroup`). A banned device leaves the roster, cannot be claimed or welcomed, is refused every
delivery call and encrypted message for the channel (`not_allowed_in_group`), and an account banned on
every device stops receiving the group's events; members are told to reconcile, which commits its removal.

**What it does not change.** The server still cannot read a message or change a group: a new generation is
a new MLS group created by a member, and nothing joins it unvalidated. A reset does not let a member keep
anybody out — every device on the roster may still join the new generation by itself — and is recorded with
who asked. What a member who keeps breaking the group *can* still do is make everybody rejoin, once per
break, until a manager bans them: the server cannot tell a broken commit from a good one, so that is
contained by attribution and bans rather than prevented. Messages sent in the old generation that a device
had not yet decrypted are lost to it, as they would be after `resync_required`; what it had decrypted stays
in its cache.

### Key packages

Each device keeps up to 200 one-time key packages on the server (uploads of up to 100), plus one
reusable *last resort* package, which is handed out only when the one-time ones run out and is never
consumed. Below 10 left, the owner gets `e2ee.keypackages.low`.

## Seams for plugins

- `IDeviceStore` is created by the database driver. `IDatabaseDriver` has a default implementation that
  refuses, so a driver written before this still loads.
- `IPairingRelay` is `TryAdd`, so a plugin can hold pairings somewhere shared.
- `IErasureListener` (`TryAddEnumerable`, in `Users/`) is told when an account is erased, by `UserService`
  on leaving and by `RetentionCleanupService` when a preserved account expires. `ErasedMemberCleanup` is
  the one here: it revokes the devices and drops the vault, authenticator and recovery waits, keeping the
  identity key.
- `IDeviceListener` (`TryAddEnumerable`) is told when a device is added or revoked, or an identity is
  reset. The MLS delivery service will use it to remove revoked devices from groups.
- `ISessionStore.BindDevice` / `RemoveAllForDevice` have refusing defaults, so an older session store
  still loads.
- `UserSession.DeviceId` is how any service can tell whether its caller is bound.
- `IE2eeMembershipPolicy` (`TryAdd`) decides who belongs in a channel's group.
- `IMlsGroupStore`, `IKeyPackageStore` and `IWelcomeStore` are driver factories with refusing defaults.
- `E2eeOptions`:
  - identities: devices per user, challenge lifetime, pairing lifetime, users per listing
  - delivery: message size, key packages per device and per upload, low watermark, Welcome recipients,
    log length, sync page size
  - group recovery: `GroupResetCooldown`, `GroupCreatorReservation`, `GroupInfoGrace`

Ed25519 comes from BouncyCastle, wrapped in
[`Security/Ed25519Signatures`](../RaindropServer/Security/Ed25519Signatures.cs), the only file that
references it, because .NET has no built-in Ed25519.
