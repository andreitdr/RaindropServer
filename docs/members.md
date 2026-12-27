# Members

Domain code: [`RaindropServer/Members/`](../RaindropServer/Members/). Wire surface:
`raindrop.v1.MemberService` ([`members.proto`](../../RaindropProto/raindrop/v1/members.proto)): the roster
(`ListMembers`), and removing members and inviting new ones (below), served by
[`MemberGrpcService`](../RaindropServer.Grpc/Services/AccountServices.cs).

## The roster is not a table

There is no membership table — **a member is an active user.** A Raindrop server is one place rather
than a directory of many, so `MemberService` reads the user store (see [Users](users.md)) and asks an
`IPresenceTracker` for the half that is not persisted: presence.

## Presence is derived, never stored

[`PresenceStatus`](../RaindropServer/Members/PresenceStatus.cs) is `Online` or `Offline`.
[`StreamPresenceTracker`](../RaindropServer/Members/StreamPresenceTracker.cs), the default
`IPresenceTracker`, answers it from the event stream registry: **a member is online exactly while they
have a visible [event stream](events.md) open.**

A client that sends notifications also keeps a *hidden* stream open to every server it is signed in
to, so that it hears about messages in servers it is not showing. A hidden stream does not count: it
carries no presence, and it only becomes visible when the client asks
([Hidden streams](events.md#hidden-streams)). The tracker reads `IEventConnectionRegistry.VisibleUserIds()`
for that reason. The [owner dashboard](dashboard.md) still counts every connection.

A signed-in client keeps a stream open per server and sends a heartbeat on it every 20 seconds. The
stream is closed when its session ends, and also when the heartbeats stop for
`EventOptions.HeartbeatTimeout` (60 s). Three consequences follow:

- A client that was killed rather than closed cleanly reads as offline about a minute later.
- A session alone does not count. A client that logged in but has not opened its stream is not
  listening, so it is not "around". Neither is one that has only a hidden stream.
- Everybody reads as offline after a server restart, until their clients reconnect.

The tracker is a seam: a server that wants a different idea of presence (members setting their own
status, say) replaces `IPresenceTracker` and nothing else changes.

### Presence is pushed

[`PresenceBroadcaster`](../RaindropServer/Members/PresenceBroadcaster.cs) is an `IEventStreamListener`
and an `ISessionListener`. It runs when a member's first visible stream opens or last one closes or is hidden, and after
every sign-in, logout or departure. Each time, it asks the `IPresenceTracker` for that
member's presence and publishes `member.presence` (see [Events](events.md)). It asks the tracker rather
than reading streams itself, so a server that swaps in a different idea of presence gets events that
agree with its roster. The event carries the state, not a transition, so a second device opening its
stream re-announces `online`. Repeating a state is harmless; missing a transition would not be.

### Why the enum is easy to extend

`PresenceStatus` is deliberately open-ended, and the thing that makes adding to it cheap is that
nothing persists its numeric values. It is **declared in the order a roster shows them**, and sorted
on that declaration order — so adding `Idle` or `DoNotDisturb` means inserting a value between
`Online` and `Offline`, with no renumbering, no migration, and no separate ranking table. On the wire it
is the protobuf enum `raindrop.v1.Presence`; a new status takes the next free number there, whatever
its place in a roster. Clients sort by their own copy of the display order, never by the numbers, and
a value a client is too old to know decodes to `PRESENCE_UNSPECIFIED`, which it shows as offline.

The registry answers presence for the whole roster in one call, `IEventConnectionRegistry.VisibleUserIds()`,
so building a roster costs one call regardless of how many members it has.

## Paging

The roster is **unpaged**: `IUserStore.ListByStatusAsync` is what it reads, and a list sorted by
presence can't be paged by the database anyway, since presence isn't a stored column. A server large
enough to need paging here needs presence to live somewhere queryable first.

## Naming trap: `presence` is not `state`

A member's `presence` (`online`/`offline`) is not their `state`. `state` (`active`, `left_preserved`,
`erased`, `removed`) is the membership lifecycle from [Users](users.md); `presence` is only whether they are
around right now, listening on an event stream. **Members who have left, or were removed, do not appear in the
roster at all**, regardless of `presence`.

## Removing members: kick and ban

[`ModerationService`](../RaindropServer/Members/ModerationService.cs) lets a moderator put someone out of the
server. It is server-wide, not per channel: for a channel-level ban from an MLS group see
[E2EE](e2ee.md).

- **Kick** (`RemovalKind.KICK`) needs `kick_members` and an `until`: the member is out until then, at most
  `users.maximumKickDays` ahead (30 by default, see [Configuration](configuration.md#users)).
- **Ban** (`RemovalKind.BAN`) needs `ban_members` and no `until`: it holds until someone lifts it
  (`UnbanMember`). An optional `reason` (up to 500 characters) is kept with it.
- **Who may be removed.** Nobody removes themselves, anyone holding the owner role, or anyone whose role
  permissions are not a subset of the caller's (`cannot_remove_member`). It generalises the admin-mute rule
  in [Voice](voice.md) and "nobody hands out what they do not hold" in
  [Roles & permissions](roles-and-permissions.md).
- **The ban row.** One per account, in `raindrop_server_bans`; removing again replaces it.
- **What happens to an active member** (only if they were `Active`): the account becomes `Removed` (it keeps
  its username and data, with no expiry sweep), their [event streams](events.md#how-a-stream-ends) end with
  `removed_from_server`, their sessions end, session listeners are told, and `member.left` is published with
  `reason` `kicked` or `banned`. `RolePermissionResolver` grants a non-active member nothing, and the roster
  leaves them out. `GroupMembershipReconciler` then has the members commit them out of every channel's MLS
  group, so no per-channel `BanFromGroup` is needed. Their devices are kept, so an unban needs no re-pairing.
- **Someone who already left** (data preserved or erased) can still be banned: their state is unchanged and
  the ban row alone keeps them out. Preserved data still expires on time.
- **Coming back.** The ban row is checked by UUID whatever the account's state, so an erased account cannot
  register again around a ban (`banned`; for a kick `ErrorInfo.metadata["until"]` is its end, ISO-8601 UTC). An
  expired kick is deleted lazily and the member returns as normal. See
  [Admission](#admission-who-may-join).
- **The console and the dashboard** use the `*FromConsoleAsync` twins, which skip the permission checks but keep
  every other rule. The console has `kick`, `ban`, `unban` and `bans`; see
  [Dashboard](dashboard.md#removing-members-and-invites).

Known limit: someone banned can make a new identity. On an invite-only server that needs a new invite, which is
the real defence.

## Invites

Invites are how an invite-only server (`users.registration` `invite`) lets people in. They need
`create_invites`.

- **Codes** ([`InviteCodes`](../RaindropServer/Members/ModerationService.cs)): 16 characters of Crockford base32 in
  groups of four, such as `7K3M-QX2R-9TBD-W4HN` (80 bits). The server stores only the SHA-256 hex of the
  *normalised* code (case, spaces and dashes ignored; `O` is read as `0`, `I` and `L` as `1`), so the code is
  returned **once**, by `CreateInvite`, and cannot be shown again.
- **Limits**: optional `max_uses` (at least 1) and `expires_at` (in the future); otherwise `invalid_invite`.
- **Using one** is a single `UPDATE … SET uses = uses + 1 WHERE <still usable>`, so two people racing for the
  last use cannot both win. `raindrop_invite_uses` records who joined with which code.
- `ListInvites` returns only invites still usable; `RevokeInvite` withdraws one (a withdrawn code is
  `invite_invalid` like an unknown, used up or expired one).

## Admission: who may join

[`IAdmissionPolicy`](../RaindropServer/Users/IAdmissionPolicy.cs) is the seam `UserService` asks before an
account is created or brought back, with an `AdmissionRequest(UserId, Kind, InviteCode)` where `Kind` is
`NewAccount` or `Returning`. It is asked by `RegisterForDeviceAsync`, `RejoinForDeviceAsync` and `UserService.CheckReturningAsync`, which
`DeviceAuthService.CompleteAsync` calls for a removed account before adding anything (so a removed member
cannot even register a new device). The default, `Members/ModerationAdmission`:

1. A ban or a kick in force for the UUID is `banned`.
2. On `users.registration` `invite`, a `NewAccount` needs a valid invite: `invite_required` without one,
   `invite_invalid` with one that is unknown, used up, expired or withdrawn.
3. An invite presented on an open server is still spent, so who joined with which stays whole.

Members who left on their own, and removed members whose removal is over, return without a code.
`GetServerInfo` tells clients which mode applies (`registration`), and `CompleteAuth` carries
`invite_code`.

## Profiles

A member can set a profile on this server: a picture (a square JPEG, 256 px, at most 60 KiB) and an "about"
line (at most 190 characters). Usernames stay the only names; there is no display name. **The server cannot
read a profile.** It stores the sealed blob the client made and learns only that it exists, its size and when
it changed. Capability `members.profiles.v1`, always advertised.

- **Sealing.** The client seals the profile under a *profile key*, derived from the person's root secret and
  the server's identity key, so every device of theirs has the same key with nothing to sync. The blob is
  RaindropCrypto's `RDPF` format and is bound to the owner's user id, so the server cannot pass one member's
  profile off as another's. See [E2EE](e2ee.md#member-profiles).
- **Who can open it.** Other members get the key from the person's encrypted messages
  (`MessagePayload.profile_key`). Until a member has read a message from someone, they show that person's
  initial.
- **`SetProfile`** stores the caller's blob (at most 64 KiB, else `profile_too_large`); an empty blob removes
  it. It returns when it was stored. Every member is sent `member.profile`.
- **`GetProfiles`** takes at most 12 user ids (else `too_many_profiles`) and returns the sealed profiles of
  those that are active members and have one. `ListMembers` gives each member's `profile_updated_at`, so a
  client knows when to ask again.
- **Leaving.** A member who left and kept their data keeps their profile for a return, but it is not
  returned while they are away. When an account is erased, on leaving or when a preserved account's retention runs
  out, its profile is deleted (`ErasedMemberProfileCleanup`, an `IErasureListener`).
- **Known limits.** There is no key rotation: someone who once read a message from a member can keep opening
  that member's profile changes, even after a block. Profiles are per server. Migration 0013 removes the profiles an
  earlier build left behind when a preserved account's retention ran out, except where the same account has registered
  again since: it keeps the old one until it sets a new one or is erased again.

Code: [`Members/MemberProfiles.cs`](../RaindropServer/Members/MemberProfiles.cs), stored in
`raindrop_member_profiles` (migration 0008; migration 0013 clears out rows left for erased accounts).

## Member API

| RPC | Auth | Purpose |
|---|---|---|
| `MemberService.ListMembers` | ✓ | Every active member, with `presence` and `profile_updated_at`, ordered by presence then username |
| `MemberService.RemoveMember` | ✓ | Kick (with `until`) or ban a member, optionally with a `reason`; returns the `Ban`. Needs `kick_members` / `ban_members` |
| `MemberService.UnbanMember` | ✓ | Lift a removal; needs the permission for its kind |
| `MemberService.ListBans` | ✓ | Removals in force; needs `kick_members` or `ban_members` |
| `MemberService.CreateInvite` | ✓ | New invite (optional `max_uses`, `expires_at`); returns the code once, and the `Invite`. Needs `create_invites` |
| `MemberService.ListInvites` | ✓ | Invites still usable; needs `create_invites` |
| `MemberService.RevokeInvite` | ✓ | Withdraw an invite; needs `create_invites` |
| `MemberService.SetProfile` | ✓ | Store or (empty) remove the caller's sealed profile; returns `updated_at` |
| `MemberService.GetProfiles` | ✓ | The sealed profiles of up to 12 members, those that have one |

`Ban` is `{user_id, username?, kind, until?, reason?, removed_by?, removed_at}` (`removed_by` is absent when
the owner did it at the console or dashboard) and `Invite` is
`{invite_id, created_by?, created_at, expires_at?, max_uses?, uses}`.

Error codes: `invalid_session`, `missing_permission`, `member_not_found` (`NOT_FOUND`),
`cannot_remove_member` and `banned` / `invite_required` / `invite_invalid` (`PERMISSION_DENIED`),
`invalid_removal`, `invalid_invite`, `profile_too_large` and `too_many_profiles` (`INVALID_ARGUMENT`), and `removed_from_server` ending an event stream.
See [errors](../../RaindropProto/docs/errors.md#reasons).

### Domain contracts

Defined in [`RaindropServer/Members/MemberContracts.cs`](../RaindropServer/Members/MemberContracts.cs);
on the wire, `Member` and `ListMembersResponse`:

- `Member(UserId, Username, Presence, ProfileUpdatedAt)` — one roster row; `ProfileUpdatedAt` is null without a profile.
- `MemberListResponse(Members)` — every active member, ordered by presence then username.

## Related

- [Users](users.md) — the source of who's active and who holds a session, and the `removed` state.
- [Events](events.md) — `member.joined`, `member.renamed`, `member.left`, `member.presence` and `member.profile`.
- The client's [members & presence doc](../../RaindropClient/docs/members-presence.md) — how the
  roster follows these events and is rendered.
