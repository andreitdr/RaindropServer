# Members

Who is on a server and whether they are around, how members are removed and invited, and the profiles they can
set. The code is in [`RaindropServer/Members/`](../RaindropServer/Members/). On the wire it is
`raindrop.v1.MemberService` ([`members.proto`](../../RaindropProto/raindrop/v1/members.proto)), served by
[`MemberGrpcService`](../RaindropServer.Grpc/Services/AccountServices.cs).

## Contents

- [The roster](#the-roster)
  - [A member is an active user](#a-member-is-an-active-user)
  - [`presence` is not `state`](#presence-is-not-state)
  - [Paging](#paging)
- [Presence is derived, never stored](#presence-is-derived-never-stored)
  - [Presence is pushed](#presence-is-pushed)
  - [Adding a status](#adding-a-status)
- [Removing members: kick and ban](#removing-members-kick-and-ban)
  - [Kicks and bans](#kicks-and-bans)
  - [What happens to the member](#what-happens-to-the-member)
  - [Coming back](#coming-back)
  - [From the console and the dashboard](#from-the-console-and-the-dashboard)
- [Invites](#invites)
- [Admission: who may join](#admission-who-may-join)
- [Profiles](#profiles)
  - [Sealing and opening](#sealing-and-opening)
  - [Storing and fetching](#storing-and-fetching)
  - [Known limits](#known-limits)
- [Member API](#member-api)
  - [Messages](#messages)
  - [Error codes](#error-codes)
  - [Domain contracts](#domain-contracts)
- [Related](#related)

## The roster

### A member is an active user

There is no membership table. A Raindrop server is one place rather than a directory of many, so `MemberService`
reads the active accounts from the user store (see [Users](users.md)) and asks an `IPresenceTracker` for the part
that is not persisted, which is presence.

### `presence` is not `state`

A member's `presence` (`online` or `offline`) is only whether they are around right now, listening on an event
stream. Their `state` (`active`, `left_preserved`, `erased`, `removed`) is the membership lifecycle from
[Users](users.md#lifecycle). Members who have left, or were removed, do not appear in the roster at all, whatever
their presence.

### Paging

The roster is unpaged. `IUserStore.ListByStatusAsync` is what it reads, and the database could not page a list
sorted by presence anyway, since presence is not a stored column. A server large enough to need paging here needs
presence to live somewhere queryable first.

## Presence is derived, never stored

[`PresenceStatus`](../RaindropServer/Members/PresenceStatus.cs) is `Online` or `Offline`.
[`StreamPresenceTracker`](../RaindropServer/Members/StreamPresenceTracker.cs), the default `IPresenceTracker`,
answers it from the event stream registry: **a member is online exactly while they have a visible
[event stream](events.md) open.**

A client that sends notifications also keeps a *hidden* stream open to every server it is signed in to, so that it
hears about messages in servers it is not showing. A hidden stream carries no presence, and becomes visible only
when the client asks ([Hidden streams](events.md#hidden-streams)). That is why the tracker reads
`IEventConnectionRegistry.VisibleUserIds()`. It answers for the whole roster in one call, however many members
there are. The [owner dashboard](dashboard.md) still counts every connection.

A signed-in client keeps a stream open per server and sends a heartbeat on it every 20 seconds. The stream is
closed when its session ends, and also when the heartbeats stop for `EventOptions.HeartbeatTimeout` (60 s). So:

- A client that was killed rather than closed cleanly reads as offline about a minute later.
- A session alone does not count. A client that signed in but has not opened its stream is not listening, and
  neither is one that has only a hidden stream.
- Everybody reads as offline after a server restart, until their clients reconnect.

A server that wants a different idea of presence, such as members setting their own status, replaces
`IPresenceTracker` and nothing else changes.

### Presence is pushed

[`PresenceBroadcaster`](../RaindropServer/Members/PresenceBroadcaster.cs) is an `IEventStreamListener` and an
`ISessionListener`. It runs when a member's first visible stream opens, when their last one closes or is hidden,
and after every sign-in, logout or departure. Each time, it asks the `IPresenceTracker` for that member's presence
and publishes `member.presence` (see [Events](events.md)). It does not read streams itself, so a server that swaps
in a different idea of presence gets events that agree with its roster.

The event carries the state, not a transition, so a second device signing in announces `online` again. Repeating a
state is harmless, and missing a transition would not be.

### Adding a status

`PresenceStatus` is meant to grow, and adding to it is cheap because nothing persists its numeric values. It is
declared in the order a roster shows them, and sorted on that declaration order. Adding `Idle` or `DoNotDisturb`
means inserting a value between `Online` and `Offline`, with no renumbering, no migration and no separate ranking
table.

On the wire it is the protobuf enum `raindrop.v1.Presence`. A new status takes the next free number there, whatever
its place in a roster. Clients sort by their own copy of the display order, never by the numbers. A value a client
is too old to know is treated as `PRESENCE_UNSPECIFIED`, which it shows as offline.

## Removing members: kick and ban

[`ModerationService`](../RaindropServer/Members/ModerationService.cs) lets a moderator put someone out of the
server. It is server-wide. For keeping a device or account out of one channel's MLS group, see
[E2EE](e2ee.md#cooldown-managers-and-bans).

### Kicks and bans

| | Kick (`REMOVAL_KIND_KICK`) | Ban (`REMOVAL_KIND_BAN`) |
|---|---|---|
| Permission | `kick_members` | `ban_members` |
| `until` | required, in the future, at most `users.maximumKickDays` ahead (30 by default, see [Configuration](configuration.md#users)) | must be absent |
| Lasts | until then | until someone lifts it (`UnbanMember`) |

Either may carry a `reason` of up to 500 characters, kept for the moderators who read the ban list. The member
removed is never shown it.

Nobody can remove themselves, anyone holding the owner role, or anyone whose role permissions are not a subset of
the caller's (`cannot_remove_member`). This generalises the admin-mute rule in [Voice](voice.md) and "nobody hands
out what they do not hold" in [Roles & permissions](roles-and-permissions.md#who-may-change-what).

A removal is one row per account in `raindrop_server_bans`. Removing again replaces it.

### What happens to the member

If the member was `Active`:

- The account becomes `Removed`. It keeps its username and data, with no expiry sweep.
- Their [event streams](events.md#how-a-stream-ends) end with `removed_from_server`, their sessions end, and session
  listeners are told.
- `member.left` is published with `reason` `kicked` or `banned`.
- `RolePermissionResolver` grants a non-active member nothing, and the roster leaves them out.
- `GroupMembershipReconciler` has the members commit them out of every channel's MLS group, so no per-channel
  `BanFromGroup` is needed.
- Their devices are kept, so an unban needs no re-pairing.

Someone who already left, with data preserved or erased, can still be banned. Their state is unchanged and the ban
row alone keeps them out. Preserved data still expires on time.

### Coming back

The ban row is checked by UUID whatever the account's state, so an erased account cannot register again around a
ban. The refusal is `banned`, and for a kick `ErrorInfo.metadata["until"]` is its end in ISO-8601 UTC. An expired
kick is deleted when it is next checked, and the member returns as normal. See
[Admission](#admission-who-may-join).

Someone banned can still make a new identity. On an invite-only server that needs a new invite, which is the real
defence.

### From the console and the dashboard

These use the `*FromConsoleAsync` twins, which skip the permission checks but keep every other rule. The console has
`kick`, `ban`, `unban` and `bans`. For the dashboard see
[Removing members and invites](dashboard.md#removing-members-and-invites).

## Invites

Invites are how an invite-only server (`users.registration` set to `invite`) lets people in. Making, listing and
withdrawing them needs `create_invites`.

- **Codes** ([`InviteCodes`](../RaindropServer/Members/ModerationService.cs)) are 16 characters of Crockford base32
  in groups of four, such as `7K3M-QX2R-9TBD-W4HN` (80 bits). The server stores only the SHA-256 hex of the
  normalised code: case, spaces and dashes are ignored, `O` is read as `0`, and `I` and `L` as `1`. The code is
  therefore returned once, by `CreateInvite`, and cannot be shown again.
- **Limits** are optional: `max_uses` (at least 1) and `expires_at` (in the future). Anything else is
  `invalid_invite`.
- **Using one** is a single `UPDATE … SET uses = uses + 1 WHERE <still usable>`, so two people racing for the last
  use cannot both win. `raindrop_invite_uses` records who joined with which code.
- **`ListInvites`** returns only invites still usable. `RevokeInvite` withdraws one, and a withdrawn code is
  `invite_invalid`, like an unknown, used up or expired one.

## Admission: who may join

`UserService` asks every [`IAdmissionPolicy`](../RaindropServer/Users/IAdmissionPolicy.cs) before an account is
created or brought back, with an `AdmissionRequest(UserId, Kind, InviteCode)` where `Kind` is `NewAccount` or
`Returning`. It asks from `RegisterForDeviceAsync`, `RejoinForDeviceAsync` and `UserService.CheckReturningAsync`.
`DeviceAuthService.CompleteAsync` calls the last for a removed account before adding anything, so a removed member
cannot even register a new device.

The default policy is `Members/ModerationAdmission`:

1. A ban or a kick in force for the UUID is `banned`.
2. With `users.registration` set to `invite`, a `NewAccount` needs a valid invite: `invite_required` without one,
   `invite_invalid` with one that is unknown, used up, expired or withdrawn.
3. An invite presented on an open server is still spent, so the record of who joined with which stays complete.

`ErasedAccountRoles` runs ahead of it, and clears the roles a returning erased account left behind
([Roles & permissions](roles-and-permissions.md#the-two-built-in-roles)).

Members who left on their own, and removed members whose removal is over, return without a code. `GetServerInfo`
tells clients which mode applies (`registration`), and `CompleteAuth` carries `invite_code`.

## Profiles

A member can set a profile on this server: a picture (a square JPEG, 256 px, at most 60 KiB) and an "about" line (at
most 190 characters). The client enforces those, because **the server cannot read a profile.** It stores the sealed
blob the client made and learns only that it exists, its size and when it changed. Usernames stay the only names;
there is no display name. The capability is `members.profiles.v1`, always advertised.

### Sealing and opening

The client seals the profile under a *profile key*, derived from the person's root secret and the server's identity
key, so every device of theirs has the same key with nothing to sync. The blob is RaindropCrypto's `RDPF` format and
is bound to the owner's user id, so the server cannot pass one member's profile off as another's. See
[E2EE](e2ee.md#member-profiles).

Other members get the key from the person's encrypted messages (`MessagePayload.profile_key`). Until a member has
read a message from someone, they show that person's initial.

### Storing and fetching

- **`SetProfile`** stores the caller's blob (at most 64 KiB, else `profile_too_large`). An empty blob removes it. It
  returns when it was stored, and every member is sent `member.profile`.
- **`GetProfiles`** takes at most 12 user ids (else `too_many_profiles`) and returns the sealed profiles of those
  that are active members and have one. `ListMembers` gives each member's `profile_updated_at`, so a client knows
  when to ask again.
- **Leaving.** A member who left and kept their data keeps their profile for a return, but it is not returned while
  they are away. When an account is erased, on leaving or when a preserved account's retention runs out, its profile
  is deleted (`ErasedMemberProfileCleanup`, an `IErasureListener`).

The code is [`Members/MemberProfiles.cs`](../RaindropServer/Members/MemberProfiles.cs), and the table is
`raindrop_member_profiles` (migration 0008; migration 0013 clears out rows left for erased accounts).

### Known limits

- There is no key rotation. Someone who once read a message from a member can keep opening that member's profile
  changes, even after a block.
- Profiles are per server.
- An earlier build left the sealed profile behind when a preserved account's retention ran out. Migration
  `0013_erased_member_profiles` removes those rows on upgrade, except where the same account has registered again
  since: it is no longer erased, so the old profile is still its profile until it sets a new one or is erased again.

## Member API

Every call needs a session.

| RPC | Purpose |
|---|---|
| `MemberService.ListMembers` | Every active member, with `presence` and `profile_updated_at`, ordered by presence then username |
| `MemberService.RemoveMember` | Kick (with `until`) or ban a member, optionally with a `reason`; returns the `Ban`. Needs `kick_members` or `ban_members` |
| `MemberService.UnbanMember` | Lift a removal; needs the permission for its kind. Returns `changed`, false when there was nothing to lift |
| `MemberService.ListBans` | Removals in force; needs `kick_members` or `ban_members` |
| `MemberService.CreateInvite` | New invite (optional `max_uses`, `expires_at`); returns the code once, and the `Invite`. Needs `create_invites` |
| `MemberService.ListInvites` | Invites still usable; needs `create_invites` |
| `MemberService.RevokeInvite` | Withdraw an invite; needs `create_invites`. Returns `changed`, false when it could no longer be used |
| `MemberService.SetProfile` | Store or (empty) remove the caller's sealed profile; returns `updated_at` |
| `MemberService.GetProfiles` | The sealed profiles of up to 12 members, those that have one |

### Messages

- `Ban` is `{user_id, username?, kind, until?, reason?, removed_by?, removed_at}`. `removed_by` is absent when the
  owner did it at the console or dashboard.
- `Invite` is `{invite_id, created_by?, created_at, expires_at?, max_uses?, uses}`. `created_by` is absent in the
  same case.

### Error codes

| Status | Codes |
|---|---|
| `UNAUTHENTICATED` | `invalid_session` |
| `NOT_FOUND` | `member_not_found` |
| `PERMISSION_DENIED` | `missing_permission`, `cannot_remove_member`, `banned`, `invite_required`, `invite_invalid` |
| `INVALID_ARGUMENT` | `invalid_removal`, `invalid_invite`, `profile_too_large`, `too_many_profiles` |

`removed_from_server` ends an event stream. See [errors](../../RaindropProto/docs/errors.md#reasons).

### Domain contracts

Defined in [`RaindropServer/Members/MemberContracts.cs`](../RaindropServer/Members/MemberContracts.cs). On the wire
they are `Member` and `ListMembersResponse`.

- `Member(UserId, Username, Presence, ProfileUpdatedAt)`: one roster row. `ProfileUpdatedAt` is null without a
  profile.
- `MemberListResponse(Members)`: every active member, ordered by presence then username.

## Related

- [Users](users.md): who is active and who holds a session, and the `removed` state.
- [Events](events.md): `member.joined`, `member.renamed`, `member.left`, `member.presence` and `member.profile`.
- The client's [members & presence doc](../../RaindropClient/docs/members-presence.md): how the roster follows these
  events and is rendered.
