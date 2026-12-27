# Users

Domain code: [`RaindropServer/Users/`](../RaindropServer/Users/). Wire surface: `raindrop.v1.UserService`
([`users.proto`](../../RaindropProto/raindrop/v1/users.proto)), served by
[`UserGrpcService`](../RaindropServer.Grpc/Services/AccountServices.cs). `UserService` owns every rule, so
the gRPC service stays thin and database drivers stay dumb. The domain's contracts live in the library
next to `UserService` (in [`Contracts.cs`](../RaindropServer/Users/Contracts.cs)); the gRPC layer maps
them to protobuf (see [gRPC services](grpc-services.md)).

## Lifecycle

The state machine to keep straight is [`UserStatus`](../RaindropServer/Users/UserStatus.cs):
`unregistered` → `active` → (`left_preserved`, `erased` or `removed`), with `left_preserved` able to return to
`active` by signing in again, and `removed` returning when the kick ends or the ban is lifted.

- **First sign-in is registration.** A client arrives with only its GUID and a device key, claims an
  unused username, and gets a session back in the same call (`CompleteAuth`, below) — there is no
  separate "create account" step before that. There are no passwords: the account belongs to whoever
  holds a device key its identity key certified.
- **Usernames are unique per server**, compared on a lower-cased `username_normalized` column with a
  unique index. The same person can be `alice` on one server and `alice42` on another.
- **Sessions live in memory only** ([`InMemorySessionStore`](../RaindropServer/Users/InMemorySessionStore.cs))
  and are deliberately never persisted — a server restart logs everyone out. Clients log out when they
  close; a 12-hour idle timeout is the backstop (`UserOptions.SessionIdleTimeout`). An open event
  stream renews its session; a lapsed one is forgotten when its token is next used, or by
  `SessionSweepService` within ten minutes (`ISessionStore.RemoveExpired`).
- **Leaving preserves or erases**, the caller's choice (`LeaveRequest.PreserveData`):
  - `LeftDataPreserved` keeps the username (still reserved, nobody else can claim it) until `data_expires_at`, capped at two years by `UserOptions.MaximumDataRetention`.
    [`RetentionCleanupService`](../RaindropServer/Users/RetentionCleanupService.cs) sweeps expired
    preserved accounts on a timer and at startup.
  - `Erased` nulls the username immediately. The account's public identity key is kept (its devices
    are revoked), so the id can come back only with the identity that held it (see below). What is bound
    to that key is kept with it: the recovery authority (a random public key, a sealed blob and a lookup id)
    and, for 30 days, the displaced authenticators, with the current authenticator moved among them, so
    erasing and registering the id again cannot take the owner's recovery words away
    ([E2EE](e2ee.md#replacing-the-identity)).
  - Before either is written, every registered [`ILeaveGuard`](../RaindropServer/Users/ILeaveGuard.cs)
    may refuse the leave by throwing. The roles subsystem's `OwnerLeaveGuard` refuses an *erasing*
    leave by the only owner (`last_owner`): nobody could ever log in as that UUID again, so the server
    would be left without an owner. A preserved leave is allowed, because the owner can rejoin.
  - Leaving needs a session bound to a device (`device_required` otherwise); there is no password to
    confirm it with.
  - Once the account row is erased, `UserService.LeaveAsync` and `RetentionCleanupService` (for a
    preserved account whose window closed) call every registered
    [`IErasureListener`](../RaindropServer/Users/IErasureListener.cs). `ErasedMemberCleanup` is the
    E2EE one: it revokes the devices and drops the vault, authenticator and waits, but keeps the identity key and the recovery authority.
    `ErasedMemberProfileCleanup` deletes the sealed profile. A
    listener that throws is reported and stepped over. Register yours with `TryAddEnumerable`.
- **A moderator can remove a member** (`Removed`, state name `removed`): kicked until a time, or banned
  ([Members](members.md#removing-members-kick-and-ban)). The account keeps its username and data, with no
  expiry sweep, and a removed member's sessions and event streams end. Before an account is created or
  brought back, `UserService` asks an [`IAdmissionPolicy`](members.md#admission-who-may-join): from
  `RegisterForDeviceAsync`, `RejoinForDeviceAsync` and `CheckReturningAsync`. A refusal is `banned`, `invite_required` or `invite_invalid`.
- **The UUID row always survives**, whichever path was taken. Messages are linked to the UUID, so an
  erased account leaves a tombstone row rather than a deleted one — and that same UUID may register
  again from scratch later, but only with the identity key it had: `CompleteAuth` refuses any other
  identity's certificate for an erased id (`invalid_credentials`) before anything is written. When it
  does register again, the
  [`ErasedAccountRoles`](../RaindropServer/Roles/ErasedAccountRoles.cs) admission policy (registered
  ahead of the moderation one) first clears the roles the erased account left behind, so they cannot
  pass to the new account; if it was the only owner it refuses with `last_owner` until the server's
  owner gives the role to another member from the console. The same goes for the copies of their *deleted* messages in the
  [archive](messages.md#the-deleted-message-archive): erasing an account does not erase them.

## Signing in with a device key

`E2ee/DeviceAuthService`, served as `UserService.BeginAuth` and `CompleteAuth` (both anonymous). **This is
the only way to sign in: the password calls (`Register`, `Login`, `Rejoin`, `ChangePassword`) are gone.**
An account belongs to whoever holds a device key that the account's identity key has certified.

1. `BeginAuth(user_id)` returns a 32-byte nonce, good once, for `E2eeOptions.ChallengeLifetime`. The answer
   is the same whether or not the UUID has an account. At most 20,000 challenges are outstanding at once
   (`auth_busy` beyond that, after lapsed ones are dropped).
2. The device signs `"raindrop/auth/v1\n" ‖ u16 length of this server's identity key ‖ that key ‖ nonce`
   with its device key (`DeviceAuthService.SignedBytes`, mirroring `Session::sign_auth_challenge` in the
   Rust core). The server's own key is in there so a challenge relayed between servers is useless.
3. `CompleteAuth` (optional `invite_code`) uses the challenge up, verifies the signature, and then:

| The device is… | Needs | What happens |
|---|---|---|
| Registered and active | signature | Signs in |
| New to an active account | signature + certificate | The certificate must be signed by the account's identity key (`identity_mismatch` otherwise); the device is registered, then signs in |
| The first for a UUID with no account (or an erased one) | signature + certificate + username | The account is created, the certificate establishes its identity key |
| Anything on an account that left with data preserved | as above | The account is restored |
| Anything on a removed account | – | Refused (`banned`) while the removal is in force, **before** any device is added (`CheckReturningAsync`); once it is over, signs in as normal |
| New, with `identity_replacement` (a new identity approved by the recovery words) | signature + certificate (a **different** identity key) + the authority's signature, + a code if the account has an authenticator | The account's identity is replaced and this device is its only one ([E2EE](e2ee.md#replacing-the-identity)) |
| New, with a claim code from the server's owner | signature + certificate (any identity) + `claim_code` | The account's old identity is reset and this one takes over ([E2EE](e2ee.md#reclaiming-an-account)) |

The session is **bound to the device from the start** (`UserService.OpenDeviceSessionAsync`), so there is
no separate `BindSession` step. Other sessions of the account are left alone.

Refusals that would say whether a UUID or device exists are all `invalid_credentials`: an unknown device
with no certificate, a certificate about another user or device, a bad signature, a revoked device
presenting only its signature, and an account with no identity key that has never had a device (one an
older build made with a password) — letting a certificate establish *that* account's identity would hand
it to whoever asked first. Its owner gets it back with a claim code. A server with no
identity key answers `auth_unavailable`.

A device new to an account that has an authenticator must also send `authenticator_code`
(`authenticator_required`, `invalid_authenticator_code`, `authenticator_locked`), unless it has waited
out a recovery started with `RequestRecovery` (`recovery_pending` until then, `recovery_cancelled` if one
of the account's devices said no). All three calls are rate-limited per address, as are `CheckUsername` and `GetUserStatus` — see
[E2EE](e2ee.md#recovering-without-the-authenticator). The address is the caller's IPv4 address, or its /64
for IPv6 (an IPv4-mapped IPv6 address counts as the IPv4 one): `Security/CallerAddress`.

## Password hashing

Raindrop accounts have no passwords. Migration `0003_clear_legacy_credentials` set every
`raindrop_users.password_hash` to NULL (the column stays), and nothing writes it. `IPasswordHasher`
remains for the [owner dashboard](dashboard.md)'s own sign-in: PBKDF2-HMAC-SHA256, 210,000 iterations,
per-password salt
([`Pbkdf2PasswordHasher`](../RaindropServer/Users/Pbkdf2PasswordHasher.cs)), stored self-describing as:

```
pbkdf2-sha256$<iterations>$<salt>$<hash>
```

Storing the iteration count in the hash string means the work factor can be raised later without
invalidating every existing hash.

## User API

`raindrop.v1.UserService`, plus the handshake in `raindrop.v1.ServerService`. Authenticated RPCs take
`authorization: Bearer <token>` metadata.

| RPC | Auth | Purpose |
|---|---|---|
| `ServerService.GetServerInfo` | – | Handshake: protocol version, TLS fingerprint to pin, identity key, capabilities, `registration` (`open` or `invite`; absent = open) |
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

Defined in [`RaindropServer/Users/Contracts.cs`](../RaindropServer/Users/Contracts.cs); their protobuf
counterparts are `UserProfile`, `PublicUserProfile`, `Session` and each RPC's request and response in
`users.proto`:

- `UserProfile(UserId, Username, State, CreatedAtUtc, LastLoginAtUtc)` — the caller's own account.
- `PublicUserProfile(UserId, Username?, State)` — what another member may see about a UUID (e.g. to
  render a message author); `Username` is null once the account is erased.
- `SessionResponse(User, Token, ExpiresAtUtc)` — returned by `CompleteAuth`.
- `ChangeUsernameRequest(Username)`
- `LeaveRequest(PreserveData)`
- `UserStateResponse(UserId, State, Username?, DataExpiresAtUtc?)`
- `UsernameAvailabilityResponse(Username, Available, Reason?)`
- `LeaveResponse(State, DataExpiresAtUtc?, Message)`

### Error codes

A refusal is a gRPC status whose `ErrorInfo.reason` is the code (see
[gRPC services](grpc-services.md#errors)). Codes a client branches on: `username_taken`,
`already_registered`, `invalid_credentials`, `missing_token`, `invalid_session`, `device_required`,
`last_owner`, `invalid_username`, `invalid_payload`, and for removal and invites `banned`, `invite_required` and
`invite_invalid` (see [Members](members.md#admission-who-may-join)).

`CompleteAuth` deliberately answers `invalid_credentials` for an unknown UUID or device as well as a bad
signature, so the API cannot be used to enumerate who is registered on the server.

## Session listeners and events

[`ISessionListener`](../RaindropServer/Users/ISessionListener.cs) is the counterpart of
`IRegistrationListener` for sessions: `UserService` calls every registered one after a member's
sessions change — a session opened (sign-in), one ended (logout), or
all of them revoked (leaving). The roster uses it to announce presence, and the event
hub uses it to close streams whose token has just been revoked. Like registration listeners, one that
throws is reported and stepped over.

`UserService` also publishes `member.joined` (a new or returning account signing in), `member.renamed` and `member.left`
itself — see [Events](events.md).

`ISessionStore.IsActive(token)` answers whether a token is still live **without** sliding its idle
timeout, which `TryValidate` does. The event hub asks it before every delivery; sliding there would let
a busy server keep an abandoned session alive just by talking to it. An open event stream *does* renew
its session on a timer, deliberately — a client with a stream open is still there.

## Configuration

See [Configuration](configuration.md#users) for the `users` section of `raindrop.json`
(`dataRetentionDays`, `sessionIdleTimeoutHours`, `registration`, `maximumKickDays`). The old
`minimumPasswordLength` is still read, but only warns that it no longer does anything.

## Related

- [Members](members.md) — the roster is derived from active users plus live sessions.
- [Events](events.md) — what a connected client is told when members join, leave or log in.
- [Roles & permissions](roles-and-permissions.md) — the first UUID to register is granted the owner
  role automatically.
