# Roles & permissions

What members may do on a server, and who decides it. **A role is a named set of permissions, a member holds any
number of them, and what they may do is the union.**

The code is in [`RaindropServer/Roles/`](../RaindropServer/Roles/). On the wire it is `raindrop.v1.RoleService`
([`roles.proto`](../../RaindropProto/raindrop/v1/roles.proto)), served by
[`RoleGrpcService`](../RaindropServer.Grpc/Services/CommunityServices.cs).

## Contents

- [Permissions](#permissions)
  - [The list](#the-list)
  - [Names on the wire](#names-on-the-wire)
  - [`Administrator` is expanded](#administrator-is-expanded)
  - [Dangerous defaults](#dangerous-defaults)
- [Storage](#storage)
- [The two built-in roles](#the-two-built-in-roles)
  - [`everyone`](#everyone)
  - [`owner`](#owner)
  - [Who becomes the owner](#who-becomes-the-owner)
  - [Roles of an erased account](#roles-of-an-erased-account)
- [Permission rollouts](#permission-rollouts)
- [Who may change what](#who-may-change-what)
  - [The last owner](#the-last-owner)
  - [Console and dashboard](#console-and-dashboard)
- [Resolving permissions](#resolving-permissions)
  - [What is not decided by a role](#what-is-not-decided-by-a-role)
  - [The cache](#the-cache)
- [Role API](#role-api)
  - [Domain contracts](#domain-contracts)
  - [Error codes](#error-codes)
- [Related](#related)

## Permissions

Members get roles only, never permissions directly. Roles are custom and editable per server, by a member with
`manage_roles` through the role API or by the owner from the [dashboard](dashboard.md#roles). They live on the
server and are keyed to the member's UUID.

A client is told what it may do, so it can grey out a button rather than let a request fail. It is never trusted
about it: every check runs server-side, through `IPermissionResolver`.

The permissions themselves are hard-coded per build. Each server advertises the ones it knows (`ListPermissions`,
with a title and a category for an editor), so a client talking to an older and a newer server sees each server's
own set.

### The list

[`Permission`](../RaindropServer/Roles/Permission.cs) is a `[Flags]` enum backed by `long` rather than the default
`int`, which leaves room for more than forty others. In the database they are stored by name, not as that number
(see [Storage](#storage)).

| Flag | Wire name | Category | Grants |
|---|---|---|---|
| `ViewChannel` | `view_channel` | `general` | See channels and read what's in them |
| `SendMessages` | `send_messages` | `text` | Post messages in channels |
| `AttachFiles` | `attach_files` | `text` | Add files to the messages they post |
| `Connect` | `connect` | `voice` | Join voice channels and hear the people in them |
| `Speak` | `speak` | `voice` | Talk in voice channels. Without it, a member joins as a listener |
| `Video` | `video` | `voice` | Turn their camera on in voice channels |
| `ScreenShare` | `screen_share` | `voice` | Share a screen or a window in voice channels |
| `CreateChannels` | `create_channels` | `channels` | Create new channels on this server |
| `RenameChannels` | `rename_channels` | `channels` | Rename channels, set their topics, and arrange them in order and in categories |
| `DeleteChannels` | `delete_channels` | `channels` | Delete channels, and everything inside them |
| `ManageMessages` | `manage_messages` | `moderation` | Delete other members' messages, pin and unpin messages, and set a channel's [disappearing messages](messages.md#disappearing-messages) |
| `MuteMembers` | `mute_members` | `moderation` | Mute other members in voice channels, for everyone |
| `KickMembers` | `kick_members` | `moderation` | Kick a member off the server for a while, and lift a kick |
| `BanMembers` | `ban_members` | `moderation` | Ban a member from the server until someone lifts it, and lift a ban |
| `CreateInvites` | `create_invites` | `administration` | Make, list and withdraw [invites](members.md#invites) |
| `ManageRoles` | `manage_roles` | `administration` | Create roles and hand them out to members |
| `Administrator` | `administrator` | `administration` | Every permission, including ones added later |

More about some of them:

- **`attach_files`** is checked in the channel alongside `send_messages`. See [Attachments](attachments.md).
- **`video`** is separate from `speak`, so a member can be heard without being seen. The media server refuses their
  camera without it.
- **`screen_share`** is separate from `video`. The media server refuses their share without it, and a window's sound
  additionally needs them to be able to speak.
- **`mute_members`** is checked server-wide, never per channel, because a mute for everyone follows its target into
  every call.
- **`delete_channels`** also makes somebody a manager of a channel's end-to-end encrypted group. They can reset it
  without a report, read who reset it and whose commit broke it, and ban a device or account from it
  ([E2EE](e2ee.md#recovering-a-broken-group)).
- **`administrator`** is also what it takes to review reported messages (list, resolve, dismiss, reopen) and open
  their files, server-wide. `manage_messages` is not enough.
- **`kick_members`** and **`ban_members`** are bound further by
  [who may be removed](members.md#removing-members-kick-and-ban): never yourself, an owner, or someone holding a
  permission the caller lacks.

### Names on the wire

Permissions travel as names, never as a bitfield. A client too old to know a permission lists the ones it
understands and ignores the rest, as with `PresenceStatus` and `ChannelType`.

[`PermissionNames`](../RaindropServer/Roles/Permission.cs) is the single table everything else is derived from: wire
names, titles, categories, the parser, and the catalogue `RoleService.ListPermissions` serves. Adding a permission
means adding one row to it. A row has a `Title` ("Manage roles") and a `Category`, an open set that a client files as
"other" when it does not know it. `Lookup` turns a name into a flag, and `Split` separates a stored set into known
flags and unknown names.

### `Administrator` is expanded

`Administrator` is never compared literally. `PermissionExtensions.Expand` turns it into every permission this build
has, so an administrator is never refused something merely because the bit for it wasn't set when their role was
written. That keeps the built-in owner role correct as the enum grows.

### Dangerous defaults

`RoleOptions` warns at startup when the defaults for everyone include `administrator`, `manage_roles`,
`delete_channels`, `mute_members`, `kick_members`, `ban_members` or `create_invites`. None of them is a default
member permission. It also warns when `view_channel` is missing, since new members would see an empty server.

## Storage

[`RelationalRoleStore`](../RaindropServer/Data/Relational/RelationalRoleStore.cs) stores a role's permissions by name,
one row per permission in `raindrop_role_permissions(role_id, permission)`. A name this build does not know, in a role
written by a newer build, becomes `RoleRecord.UnknownPermissions`. It grants nothing, is never sent to a client, and
is written back on every save, so editing the role here cannot erase it.

`raindrop_roles.permissions` (a `bigint`) is still written with the bits this build knows, so a downgraded older build
keeps working. A role with no name rows is read from that column. That is how roles that predate the table migrate:
lazily, written as names the next time they are saved, with no one-time copy.

One limitation follows. Edits made while an older build was running are not carried back into the name rows after
upgrading again, since only a role with no name rows falls back to the `bigint`.

## The two built-in roles

`RoleService.EnsureBuiltInRolesAsync` seeds them. `InitializeRaindropDatabaseAsync` calls it alongside the schema,
before `ServerHost.Start`. It is not a hosted service, because a hosted service has no guaranteed ordering against
Kestrel, and the very first request to a fresh server is somebody registering and expecting to own it.

### `everyone`

What an account can do here before anybody has granted it anything. Nobody is assigned it. Holding it is what being an
active member means, so the resolver folds it in for everyone, and it is refused as a target for `AssignRole` and
`UnassignRole` (`role_not_assignable`). Its permissions are editable, which is how an owner closes a server down to
read-only. Its name is not, and it cannot be deleted.

It is seeded from `RoleOptions.DefaultMemberPermissions`: view, post, attach files, create channels, connect, speak,
video and screen sharing by default. Changing that setting later does not overwrite what administrators have since made
of the role. A permission a later build introduces for everybody reaches an already-seeded `everyone` exactly once,
through a [permission rollout](#permission-rollouts).

### `owner`

Holds `Administrator`, and is neither editable nor deletable. A server whose administrative role could be stripped of
its permissions would be a server nobody could administer again.

### Who becomes the owner

The first UUID to register is granted the owner role by [`OwnerClaim`](../RaindropServer/Roles/OwnerClaim.cs), an
`IRegistrationListener` that `UserService` calls after the account row is written. The interface exists so that `Users/`
never has to learn what a role is. A listener that throws is reported and stepped over, because the account is already
written, and refusing the session at that point would lock the client out of a server it just joined.

Ownership is claimed only while nobody holds it, so the second member to register is an ordinary one. It can be turned
off with `RoleOptions.FirstMemberBecomesOwner = false`, for a server whose owner is granted the role from the console
instead (see [Configuration](configuration.md#the-owner-console)).

### Roles of an erased account

An erased account's roles do not pass to the account that comes after it. When its id registers again,
[`ErasedAccountRoles`](../RaindropServer/Roles/ErasedAccountRoles.cs), an `IAdmissionPolicy` registered ahead of the
moderation one, takes away whatever it still held (`RoleService.ClearForNewAccountAsync`). If that account was the only
owner, the registration is refused with `last_owner` until the owner role is given to another member from the console.

## Permission rollouts

[`PermissionRollouts.All`](../RaindropServer/Roles/PermissionRollouts.cs) lists what newer builds hand to `everyone` on
servers seeded before those permissions existed:

- `new("voice", Connect | Speak)`
- `new("attachments", AttachFiles)`
- `new("voice-video", Video)`
- `new("voice-screen-share", ScreenShare)`

`EnsureBuiltInRolesAsync` grants each rollout not yet recorded in `raindrop_permission_rollouts`, then records it. It
grants first and records second, so a crash between the two re-applies an OR that changes nothing. Each one is offered
exactly once, so an owner who takes the permissions away afterwards keeps them away. A fresh server records every
rollout. If its seed left one of these permissions out, that is what its owner configured, and nothing is added.

The list lives in code because the shipped `raindrop.json` names the default permissions explicitly, and an owner's
older copy of it must not decide whether members ever receive a permission it predates.
`IRoleStore.ListAppliedRolloutsAsync` and `MarkRolloutAppliedAsync` have default implementations that throw
`NotSupportedException`, so a third-party store written before rollouts still compiles. Seeding then carries on without
them.

## Who may change what

Every write goes through `RoleService`, under two rules:

1. **The built-in roles are protected**, as above.
2. **Nobody may hand out what they do not hold.** Creating, editing, deleting, assigning or unassigning a role is
   refused unless the caller already holds every permission involved. For an edit, that means both the set the role
   already grants and the set it is being given, or editing would be escalation by another route.

So `ManageRoles` lets somebody delegate their own authority and no more. It is not a path to `Administrator`. Somebody
who holds `Administrator` holds everything, so the rule never stops them.

A role name is 1 to 64 characters with no control characters, and unique per server whatever its case.

### The last owner

The last member holding the owner role keeps it, because there is no account above them to put a server with no owner
right again. Ownership is transferred by granting the role to somebody else first and then, optionally, revoking it from
the original owner.

The same rule stops the only owner erasing their account when they leave:
[`OwnerLeaveGuard`](../RaindropServer/Roles/OwnerLeaveGuard.cs), an `ILeaveGuard`, refuses it with `last_owner`. Leaving
with the data preserved is allowed, since the owner can rejoin by signing in again, and keeps the role.

### Console and dashboard

`RoleService` has a core method per operation that takes the caller's permissions (`Permission? caller`). The gRPC
methods pass the caller's. The owner's [dashboard](dashboard.md#roles) uses the `CreateFromConsoleAsync`,
`UpdateFromConsoleAsync`, `DeleteFromConsoleAsync`, `AssignFromConsoleAsync`, `UnassignFromConsoleAsync` and
`GetForConsoleAsync` twins. They skip the permission check, because the owner is trusted. The built-in role rules, unique
names and the last-owner guard still apply, and the same events are published.

The console's `grant <user> <role>` and `revoke <user> <role>` go through `GrantFromConsoleAsync` and
`RevokeFromConsoleAsync`, which find the member and the role by name. They are the recovery path for a server whose owner
left. `revoke` applies the last-owner guard too: asked to take the owner role from the only member holding it, it says so
and changes nothing.

## Resolving permissions

[`RolePermissionResolver`](../RaindropServer/Roles/RolePermissionResolver.cs) is the only implementation of
`IPermissionResolver`, and every permission check in the server goes through its one method.

It re-reads membership from the user store first. A session outlives the account behind it, so without that a member who
left in one session could keep acting through a token still held in another. The same check makes it safe to keep role
assignments after somebody leaves. They grant nothing until the account is active again, and are still there if that
person rejoins.

Roles are server-wide, and they are the only source of permissions. Creating a channel grants its creator nothing, so
rename, delete and `manage_messages` need a role like everything else. An earlier build gave a channel's creator those
rights, behind `RoleOptions.ChannelCreatorModeratesOwnChannels`. Both are gone, and the
`roles.channelCreatorModeratesOwnChannels` setting is still read but only produces a warning. The resolver's
`ChannelRecord?` parameter is where per-channel role overrides would go, if ever wanted.

### What is not decided by a role

**Direct channels.** The resolver answers for a direct channel before any role, `administrator` and the owner included.
Anybody but its two members gets nothing. The two get `view_channel`. They also get `send_messages`, and `attach_files`
if their roles grant it, while `channels.allowDirectMessages` is on, their roles allow posting and neither has blocked the
other. Nobody manages one. See [Direct messages](channels.md#direct-messages).

**One's own messages.** Authors deleting their own messages is ownership, not a permission, and does not go through the
resolver.

### The cache

Drawing a channel list asks the resolver once per channel, so the union of a member's roles is cached in
[`RolePermissionCache`](../RaindropServer/Roles/RolePermissionCache.cs), and every write through `RoleService` that can
change an answer clears the whole cache. That is blunt on purpose: role changes are rare, a stale permission is a
security bug, and a cold cache costs one extra query.

It is correct because a Raindrop server is a single process, the same assumption `InMemorySessionStore` makes. A role
granted directly in SQL, bypassing the running server, is only certain to take effect on the next restart. That is why
the console's `grant` and `revoke` go through the running server's own `RoleService`.

## Role API

`raindrop.v1.RoleService`. Every call is authenticated. Reading is open to any member, because a role list isn't a secret
and a client needs it to show who moderates what. Writing needs `manage_roles` and every permission involved.

| RPC | Purpose |
|---|---|
| `ListRoles` | Every role on this server, highest position first |
| `GetMyRoles` | The caller's own roles, and what they may do server-wide |
| `ListPermissions` | The permissions this build understands, for a role editor |
| `GetRole` | One role, and the UUIDs holding it |
| `CreateRole` | Create a role |
| `UpdateRole` | Rename it, replace its permissions, or move it |
| `DeleteRole` | Delete it and take it away from everyone holding it |
| `AssignRole` | Give a member a role |
| `UnassignRole` | Take a role away from a member |
| `GetMemberRoles` | Which roles one member holds, and what they add up to |

### Domain contracts

Defined in [`RaindropServer/Roles/RoleContracts.cs`](../RaindropServer/Roles/RoleContracts.cs). On the wire a role is
`raindrop.v1.Role`, its kind the enum `RoleKind`, and permissions stay `repeated string`.

- `RoleSummary(RoleId, Name, Kind, Position, Permissions, CreatedAtUtc)`: `Kind` is `custom`, `everyone` or `owner`.
- `CreateRoleRequest(Name, Permissions?, Position?)`: without a position, the role goes above every other custom one.
- `UpdateRoleRequest(RoleId, Name?, Permissions?, Position?)`: every field but `RoleId` is optional, and leaving it out
  means "leave this alone", so renaming a role can't accidentally clear what it grants. An empty permission list does
  clear them. On the wire `name` and `position` are `optional` and `permissions` is a `PermissionSet` wrapper, so absent
  and empty stay different.
- `RoleRequest(RoleId)`, `MemberRolesRequest(UserId)`, `MemberRoleRequest(UserId, RoleId)`
- `RoleListResponse(Roles)`
- `RoleDetail(Role, Members)`: the UUIDs holding a role, in grant order. Empty for `everyone`, which nobody is
  explicitly assigned.
- `MemberRolesResponse(UserId, Roles, Permissions)`: `Roles` includes `everyone` even though nobody is assigned it
  (highest position first, so it normally comes last). `Permissions` is the fully-expanded union.
- `RoleDeletedResponse(RoleId, Message)`
- `MemberRoleChangedResponse(UserId, RoleId, Changed, Message)`: the answer to `AssignRole` and `UnassignRole`.
  `Changed` is `false` when the member already held the role, or already didn't. Neither is an error, because the
  request describes a target state and that state now holds.
- `PermissionCatalogueResponse(Permissions)`: the catalogue a client builds a role editor from, each a
  `PermissionDescription(Name, Title, Category, Summary)`.

### Error codes

On top of the [user error codes](users.md#error-codes): `invalid_role_name`, `role_name_taken`, `role_not_found`,
`invalid_permission`, `role_immutable`, `role_not_assignable`, `last_owner`, `member_not_found`, `missing_permission`.

## Related

- [Channels](channels.md#permissions): what permission each channel operation needs.
- [Events](events.md): `role.created`, `role.updated`, `role.deleted` and `member.roles` are pushed to every member, from
  the API and the console alike. They are the cue for a client to re-read its channel list and `GetMyRoles`, since what it
  may see and do may have changed.
- [Configuration](configuration.md#roles): the `roles` section of `raindrop.json`.
