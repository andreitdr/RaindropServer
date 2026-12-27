# Users

An account on a Raindrop server: how it is created, signed in to, left and erased, and the calls that do it.
The code is in [`RaindropServer/Users/`](../RaindropServer/Users/). `UserService` owns every rule, so the gRPC
service stays thin and database drivers hold no logic.

On the wire it is `raindrop.v1.UserService` ([`users.proto`](../../RaindropProto/raindrop/v1/users.proto)),
served by [`UserGrpcService`](../RaindropServer.Grpc/Services/AccountServices.cs). The domain's contracts live
in the library next to `UserService`, in [`Contracts.cs`](../RaindropServer/Users/Contracts.cs), and the gRPC
layer maps them to protobuf (see [gRPC services](grpc-services.md)).

## Contents

- [Lifecycle](#lifecycle)
  - [Registering and usernames](#registering-and-usernames)
  - [Sessions](#sessions)
  - [Leaving](#leaving)
  - [Being removed by a moderator](#being-removed-by-a-moderator)
  - [Coming back after an erasure](#coming-back-after-an-erasure)
- [Signing in with a device key](#signing-in-with-a-device-key)
  - [The exchange](#the-exchange)
  - [What each device needs](#what-each-device-needs)
  - [Refusals](#refusals)
  - [The authenticator and the rate limit](#the-authenticator-and-the-rate-limit)
- [Password hashing](#password-hashing)
- [User API](#user-api)
  - [Domain contracts](#domain-contracts)
  - [Error codes](#error-codes)
- [Session listeners and events](#session-listeners-and-events)
- [Configuration](#configuration)
- [Related](#related)

## Lifecycle

[`UserStatus`](../RaindropServer/Users/UserStatus.cs) is the state machine:

| State | How an account gets there | How it leaves |
|---|---|---|
| `unregistered` | the server has never seen this UUID | the first sign-in makes it `active` |
| `active` | registering, or coming back | leaving, or being removed |
| `left_preserved` | leaving with the data preserved | signing in again makes it `active`; when retention runs out it is `erased` |
| `erased` | leaving without preserving, or retention running out | registering again with the same identity key |
| `removed` | a moderator's kick or ban | signing in again once the kick ends or the ban is lifted |

The UUID row always survives, whichever path was taken. Messages are linked to the UUID, so an erased account
leaves a tombstone row and is never deleted.

### Registering and usernames

The first sign-in is the registration. A client arrives with only its GUID and a device key, claims an unused
username, and gets a session back in the same call (`CompleteAuth`, below). There is no separate step to create
an account, and there are no passwords: the account belongs to whoever holds a device key that its identity key
certified.

Usernames are unique per server, compared on a lower-cased `username_normalized` column with a unique index. The
same person can be `alice` on one server and `alice42` on another. A username
([`UsernamePolicy`](../RaindropServer/Users/UsernamePolicy.cs)) is 3 to 32 characters: ASCII letters, digits and
`_`, `.` or `-`, starting and ending with a letter or digit, with no two separators in a row. It is ASCII only
because lookalike characters from other scripts would let two people claim names that look the same.

### Sessions

Sessions live in memory only ([`InMemorySessionStore`](../RaindropServer/Users/InMemorySessionStore.cs)) and are
deliberately never persisted, so a server restart logs everyone out. Clients log out when they close. A 12-hour
idle timeout is the backstop (`UserOptions.SessionIdleTimeout`), and every authenticated call moves it forward.

An open event stream renews its session. A lapsed session is forgotten when its token is next used, or by
`SessionSweepService` within ten minutes (`ISessionStore.RemoveExpired`).

### Leaving

`LeaveServer` needs a session bound to a device (`device_required` otherwise), since there is no password to
confirm it with. The caller chooses what happens to the data (`LeaveRequest.PreserveData`):

- **`LeftDataPreserved`** keeps the username, which nobody else can claim, until `data_expires_at`. That is
  capped at two years by `UserOptions.MaximumDataRetention`.
  [`RetentionCleanupService`](../RaindropServer/Users/RetentionCleanupService.cs) erases expired preserved
  accounts at startup and on a timer (`UserOptions.RetentionSweepInterval`, 6 hours).
- **`Erased`** nulls the username immediately and revokes the account's devices. The account's public identity
  key is kept, along with what is bound to that key: the recovery authority and, for 30 days, the displaced
  authenticators. Erasing and registering the id again therefore cannot take the owner's recovery words away
  ([E2EE](e2ee.md#what-a-claim-and-an-erasure-remove)).

Two seams take part:

- **[`ILeaveGuard`](../RaindropServer/Users/ILeaveGuard.cs)** runs before anything is written, and may refuse the
  leave by throwing. The roles subsystem's `OwnerLeaveGuard` refuses an erasing leave by the only owner
  (`last_owner`), because the server would be left without one. A preserved leave is allowed, because the owner
  can rejoin.
- **[`IErasureListener`](../RaindropServer/Users/IErasureListener.cs)** is called once the account row is erased,
  by `UserService.LeaveAsync`, or by `RetentionCleanupService` for a preserved account whose window closed.
  `ErasedMemberCleanup` is the E2EE one: it revokes the devices and drops the vault, authenticator and recovery
  waits, and keeps the identity key and the recovery authority. `ErasedMemberProfileCleanup` deletes the sealed
  [profile](members.md#profiles). A listener that throws is reported and stepped over. Register yours with
  `TryAddEnumerable`.

Erasing an account does not erase the copies of its deleted messages in the
[archive](messages.md#the-deleted-message-archive).

### Being removed by a moderator

A moderator can remove a member (`Removed`, state name `removed`): kicked until a time, or banned
([Members](members.md#removing-members-kick-and-ban)). The account keeps its username and data, with no expiry
sweep. The member's sessions and event streams end.

Before an account is created or brought back, `UserService` asks every
[`IAdmissionPolicy`](members.md#admission-who-may-join), from `RegisterForDeviceAsync`, `RejoinForDeviceAsync` and
`CheckReturningAsync`. A refusal is `banned`, `invite_required` or `invite_invalid`.

A removal can land while the same member is signing in. Signing in writes only the login time, and only while
the account is still active, and it checks again once the session exists. A sign-in under way therefore cannot
bring back a member who was just removed or erased.

### Coming back after an erasure

The UUID of an erased account may register again from scratch, but only with the identity key it had.
`CompleteAuth` refuses any other identity's certificate for an erased id (`invalid_credentials`) before anything
is written.

When it does register again, the [`ErasedAccountRoles`](../RaindropServer/Roles/ErasedAccountRoles.cs) admission
policy, registered ahead of the moderation one, first clears the roles the erased account left behind, so they
cannot pass to the new account. If it was the only owner, the policy refuses with `last_owner` until the server's
owner gives the role to another member from the console.

## Signing in with a device key

`E2ee/DeviceAuthService`, served as `UserService.BeginAuth` and `CompleteAuth` (both anonymous), is the only way
to sign in. The password calls (`Register`, `Login`, `Rejoin`, `ChangePassword`) are gone.

### The exchange

1. `BeginAuth(user_id)` returns a 32-byte nonce, good once, for `E2eeOptions.ChallengeLifetime` (2 minutes). The
   answer is the same whether or not the UUID has an account. At most 20,000 challenges are outstanding at once
   (`auth_busy` beyond that, after lapsed ones are dropped).
2. The device signs `"raindrop/auth/v1\n" ‖ u16 length of this server's identity key ‖ that key ‖ nonce` with its
   device key (`DeviceAuthService.SignedBytes`, mirroring `Session::sign_auth_challenge` in the Rust core). The
   server's own key is in there so that a challenge relayed between servers is useless.
3. `CompleteAuth` uses the challenge up, verifies the signature, and acts as the table below says. A nonce that is
   unknown, used, lapsed or issued for another UUID is `invalid_challenge`.

The session is bound to the device from the start (`UserService.OpenDeviceSessionAsync`), so there is no separate
`BindSession` step. Other sessions of the account are left alone.

### What each device needs

Every row needs the signature. The certificate is the [device's](e2ee.md#the-model), signed by an identity key.

| The device is | It also needs | What happens |
|---|---|---|
| Registered and active | nothing | Signs in |
| New to an active account | a certificate by the account's identity key (`identity_mismatch` otherwise), and a code if the account has an authenticator | The device is registered, then signs in |
| The first for a UUID with no account, or an erased one | a certificate, a username, and an `invite_code` on an invite-only server | The account is created and the certificate establishes its identity key |
| On an account that left with data preserved | as for an active account | The account is restored |
| On a removed account | as for an active account | Refused (`banned`) while the removal is in force, before any device is added (`CheckReturningAsync`). Once it is over, signs in as normal |
| New, with `identity_replacement` | a certificate by a different identity key, the recovery authority's signature, and a code if the account has an authenticator | The account's identity is replaced and this device is its only one ([E2EE](e2ee.md#replacing-the-identity)) |
| New, with a claim code from the server's owner | a certificate by any identity key, and `claim_code` | The account's old identity is reset and this one takes over ([E2EE](e2ee.md#reclaiming-an-account)) |

### Refusals

Refusals that would say whether a UUID or device exists are all `invalid_credentials`:

- an unknown device with no certificate
- a certificate about another user or device
- a bad signature
- a revoked device presenting only its signature
- an account with no identity key that has never had a device, which is one an older build made with a password

In the last case, letting a certificate establish that account's identity would hand it to whoever asked first.
Its owner gets it back with a claim code.

A server with no identity key answers `auth_unavailable`.

### The authenticator and the rate limit

A device new to an account that has an authenticator must also send `authenticator_code`
(`authenticator_required`, `invalid_authenticator_code`, `authenticator_locked`). The exception is a device that
has waited out a recovery started with `RequestRecovery`: `recovery_pending` until then, `recovery_cancelled` if
one of the account's devices said no. See
[E2EE](e2ee.md#recovering-without-the-authenticator).

`BeginAuth`, `CompleteAuth`, `RequestRecovery`, `CheckUsername` and `GetUserStatus` are rate-limited per address.
The address is the caller's IPv4 address, or its /64 for IPv6, with an IPv4-mapped IPv6 address counted as the
IPv4 one (`Security/CallerAddress`). See [the rate limit](e2ee.md#the-rate-limit).

## Password hashing

Raindrop accounts have no passwords. Migration `0003_clear_legacy_credentials` set every
`raindrop_users.password_hash` to NULL. The column stays, and nothing writes it.

`IPasswordHasher` remains for the [owner dashboard](dashboard.md)'s own sign-in. It is PBKDF2-HMAC-SHA256 with
210,000 iterations and a per-password salt ([`Pbkdf2PasswordHasher`](../RaindropServer/Users/Pbkdf2PasswordHasher.cs)),
stored as:

```
pbkdf2-sha256$<iterations>$<salt>$<hash>
```

Because the string carries the iteration count, the work factor can be raised later without invalidating every
existing hash.

## User API

`raindrop.v1.UserService`, plus the handshake in `raindrop.v1.ServerService`. Authenticated RPCs take
`authorization: Bearer <token>` metadata.

| RPC | Auth | Purpose |
|---|---|---|
| `ServerService.GetServerInfo` | – | Handshake: protocol version, TLS fingerprint to pin, identity key, capabilities, `registration` (`open` or `invite`; absent = open), and the push gateway's URL while notifications use one |
| `GetUserStatus` | – | What this UUID means here: `USER_STATE_UNREGISTERED`, `_ACTIVE`, `_LEFT_PRESERVED`, `_ERASED`, `_REMOVED` |
| `CheckUsername` | – | Uniqueness pre-check for the registration screen |
| `BeginAuth`, `CompleteAuth` | – | Sign in with a device key; registers or restores the account when needed ([above](#signing-in-with-a-device-key)) |
| `RequestRecovery` | – | Start the wait that lets a device in without an authenticator code |
| `Logout` | ✓ | End this session |
| `GetMe` | ✓ | Own profile |
| `LookupUser` | ✓ | Resolve a UUID to a display name, e.g. for a message author |
| `ChangeUsername` | ✓ | Claim a different username |
| `LeaveServer` | ✓ (bound) | Leave the server, preserving or erasing data |

### Domain contracts

Defined in [`RaindropServer/Users/Contracts.cs`](../RaindropServer/Users/Contracts.cs). Their protobuf
counterparts are `UserProfile`, `PublicUserProfile`, `Session` and each RPC's request and response in
`users.proto`.

- `UserProfile(UserId, Username, State, CreatedAtUtc, LastLoginAtUtc)`: the caller's own account.
- `PublicUserProfile(UserId, Username?, State)`: what another member may see about a UUID, e.g. to render a
  message author. `Username` is null once the account is erased.
- `SessionResponse(User, Token, ExpiresAtUtc)`: returned by `CompleteAuth`.
- `ChangeUsernameRequest(Username)`
- `LeaveRequest(PreserveData)`
- `UserStateResponse(UserId, State, Username?, DataExpiresAtUtc?)`
- `UsernameAvailabilityResponse(Username, Available, Reason?)`
- `LeaveResponse(State, DataExpiresAtUtc?, Message)`

### Error codes

A refusal is a gRPC status whose `ErrorInfo.reason` is the code (see [gRPC services](grpc-services.md#errors)).
Codes a client branches on:

| Area | Codes |
|---|---|
| Sessions | `missing_token`, `invalid_session`, `device_required` |
| Signing in | `invalid_credentials`, `invalid_challenge`, `auth_busy`, `auth_unavailable`, `rate_limited` |
| The account | `username_taken`, `invalid_username`, `already_registered`, `last_owner` |
| Removal and invites ([Members](members.md#admission-who-may-join)) | `banned`, `invite_required`, `invite_invalid` |
| Malformed requests | `invalid_payload`, `invalid_user_id` |

The authenticator, recovery, claim and replacement codes of `CompleteAuth` are in
[E2EE](e2ee.md#error-codes).

`CompleteAuth` deliberately answers `invalid_credentials` for an unknown UUID or device as well as a bad
signature, so the API cannot be used to enumerate who is registered on the server.

## Session listeners and events

[`ISessionListener`](../RaindropServer/Users/ISessionListener.cs) does for sessions what `IRegistrationListener`
does for new accounts. `UserService` calls every registered one after a member's sessions change: one opened
(sign-in), one ended (logout), or all of them ended (leaving). Removing a member and revoking a device call them
too. The roster uses it to announce presence, the event hub to close streams whose token has just been revoked,
and voice to check the member's call again. Like registration listeners, one that throws is reported and
stepped over.

`UserService` also publishes `member.joined` (a new or returning account signing in), `member.renamed` and
`member.left` itself. See [Events](events.md).

`ISessionStore.IsActive(token)` answers whether a token is still live without sliding its idle timeout, which
`TryValidate` does. The event hub asks it before every delivery. Sliding there would let a busy server keep an
abandoned session alive just by talking to it. An open event stream does renew its session on a timer,
deliberately, because a client with a stream open is still there.

## Configuration

See [Configuration](configuration.md#users) for the `users` section of `raindrop.json` (`dataRetentionDays`,
`sessionIdleTimeoutHours`, `recoveryWaitDays`, `registration`, `maximumKickDays`). The old
`minimumPasswordLength` is still read, but only warns that it no longer does anything.

## Related

- [Members](members.md): the roster, which is made of active users and their event streams.
- [Events](events.md): what a connected client is told when members join, leave or sign in.
- [Roles & permissions](roles-and-permissions.md): the first UUID to register is granted the owner role
  automatically.
