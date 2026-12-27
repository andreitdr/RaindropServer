# Channels

What every channel has in common: its lifecycle, name, place in the list and permissions, and the direct
channels between two members. Messages and calls have pages of their own.

- Domain code: [`RaindropServer/Channels/`](../RaindropServer/Channels/).
- Wire surface: `raindrop.v1.ChannelService`
  ([`channels.proto`](../../RaindropProto/raindrop/v1/channels.proto)), in
  [`RaindropServer.Grpc/Services/`](../RaindropServer.Grpc/Services/CommunityServices.cs).

## Contents

- [Kinds of channel](#kinds-of-channel)
- [Shared and per-type code](#shared-and-per-type-code)
  - [`IChannelModule`](#ichannelmodule)
- [Naming](#naming)
- [Order, categories and topics](#order-categories-and-topics)
  - [Arranging channels](#arranging-channels)
  - [Layout permissions, events and storage](#layout-permissions-events-and-storage)
- [Direct messages](#direct-messages)
  - [Opening one](#opening-one)
  - [Who can see and use it](#who-can-see-and-use-it)
  - [Blocking](#blocking)
  - [Turning direct messages off](#turning-direct-messages-off)
  - [Where they differ from other channels](#where-they-differ-from-other-channels)
- [Permissions](#permissions)
- [Channel API](#channel-api)
  - [Domain contracts](#domain-contracts)
  - [Error codes](#error-codes)
- [Related](#related)

## Kinds of channel

| Type on the wire | What it is | Code | Service |
|---|---|---|---|
| `text` | Messages in chronological order. See [Messages](messages.md) | [`Channels/Text/`](../RaindropServer/Channels/Text/) | `TextChannelService` |
| `voice` | A group call with camera video and screen sharing. See [Voice](voice.md) | [`Channels/Voice/`](../RaindropServer/Channels/Voice/) | `VoiceService` |
| `direct` | A text channel between two members. See [Direct messages](#direct-messages) | [`Channels/DirectMessages.cs`](../RaindropServer/Channels/DirectMessages.cs) | `TextChannelService` |

A LiveKit sidecar carries the audio of voice channels. On a server with no media server configured they
can still be created, but joining one is refused with `voice_unavailable`.

## Shared and per-type code

`RaindropServer/Channels/` holds what every channel has:

- the record ([`ChannelRecord.cs`](../RaindropServer/Channels/ChannelRecord.cs))
- the name policy ([`ChannelNamePolicy.cs`](../RaindropServer/Channels/ChannelNamePolicy.cs))
- the type enum ([`ChannelType.cs`](../RaindropServer/Channels/ChannelType.cs))
- [`ChannelService`](../RaindropServer/Channels/ChannelService.cs), the lifecycle: create, list, get,
  rename, delete
- [`ChannelLayoutService`](../RaindropServer/Channels/ChannelLayout.cs), the
  [order, categories and topics](#order-categories-and-topics)

`Channels/Text/` and `Channels/Voice/` hold everything true only of their own type. Voice was added
without touching `ChannelService`.

### `IChannelModule`

[`IChannelModule`](../RaindropServer/Channels/IChannelModule.cs) keeps the shared code from growing a
`switch` over channel type. It is one small registration per kind of channel, which says which
`ChannelType` it implements and how to delete what a channel of that type holds.

`ChannelService` refuses to create a type that no module claims, and this is the one check that keeps a
channel type from appearing before the code that runs it exists. It also calls the owning module when a
channel is deleted, so the shared service does not have to know what a "message" is. Adding a channel type
means adding a module and its own service, not editing `ChannelService`.

The module is handed the whole [`ChannelDeletion`](../RaindropServer/Channels/ChannelDeletion.cs) (the
channel record, who is deleting it and when) and not just an id. It can then preserve what it is about to
destroy while the channel's name still exists to describe it. `TextChannelModule` uses that to run every
[`IMessageDeletionListener`](messages.md#the-imessagedeletionlistener-seam), which is how the plaintext
messages of a deleted channel end up in the
[deleted-message archive](messages.md#the-deleted-message-archive), and only then deletes the messages.

Two modules are registered (see
[gRPC services & DI wiring](grpc-services.md#addraindropchannelsconfigure)):

- `TextChannelModule`.
- `VoiceChannelModule`, registered by `AddRaindropVoice` whether or not a media server is configured, so
  that voice channels can always be deleted. Deleting a voice channel ends its call. That part is best
  effort against the media server, because an outage there must not block the delete.

A module depends on stores and not on its type's service. Every module is a dependency of
`ChannelService`, which each type's service depends on in turn, so the reverse would be a cycle. For the
audience of its events a module uses the static `ChannelAudience.For(resolver, channel)`, which
`ChannelService.AudienceFor` itself delegates to.

## Naming

Channel names are unique per server, so `#general` means one place to everybody. Uniqueness is checked on
a lower-cased `name_normalized` column with a unique index. A name has 2 to 64 characters: ASCII letters,
digits and `_`, `.`, `-`, starting and ending with a letter or digit (`invalid_channel_name`).

The rule, the reasons and nearly the whole policy class
([`ChannelNamePolicy`](../RaindropServer/Channels/ChannelNamePolicy.cs)) are the same as for usernames
(see [Users](users.md)).

## Order, categories and topics

A server's channels have an order, can be grouped under categories, and can each have a topic. The
capability is `channels.layout.v1`, always advertised. The server can read all of it, like channel names.

**Order.** `ListChannels` returns the channels in no category first, then each category's channels in the
categories' order. Within each group the order is by `position`, then name. A new channel goes at the end
of those in no category. A server without the capability returns no categories and orders by name.

**Categories.** A category has an id, a name and a `position`. Every member sees every category, whatever
channels they can see. A server has at most 50 (`too_many_categories`). Names are 1 to 64 characters with
no control characters (`invalid_category_name`) and need not be unique. Deleting a category leaves its
channels in no category.

**Topics.** A topic is at most 1024 characters (`topic_too_long`). Control characters, line breaks
included, become spaces, and an empty topic clears it.

### Arranging channels

`ArrangeChannels` takes channel placements (channel, category or none, position) and category placements
(category, position). Only what is named moves, and the change is all or nothing.

- At most 500 of each per call, no channel or category named twice, and positions 0 to 100000
  (`invalid_arrangement`).
- An unknown category is `category_not_found`.
- The caller must be able to see every channel they move (`channel_not_found`).

### Layout permissions, events and storage

`SetChannelTopic`, `ArrangeChannels`, `CreateCategory`, `RenameCategory` and `DeleteCategory` all need
`RenameChannels`, server-wide. There is no permission of its own for this. All five are in the `changes`
rate-limit class.

A topic change sends `channel.updated` (the channel, with the recipient's own permissions). Every other
change sends `channel.layout`, built per recipient: all categories, and the placements of the channels that
member can see.

`raindrop_channels` gained `sort_order`, `category_id` and `topic`, and `raindrop_channel_categories` holds
the categories (migration 6). `RelationalChannelStore.UpdateAsync` writes only the name and topic. Order
and category are written by `IChannelLayoutStore`.

## Direct messages

A direct channel is a text channel between two members and nobody else. The capability is
`channels.direct.v1`, advertised only while `channels.allowDirectMessages` is on (the default). The code is
in [`Channels/DirectMessages.cs`](../RaindropServer/Channels/DirectMessages.cs).

The server knows who talks to whom, and when. It cannot read what they say: the messages are end-to-end
encrypted like any other.

### Opening one

There is one direct channel per pair. `OpenDirect` makes it the first time and returns the same one after
that. If both members open it at once, one wins and both get the same channel.

It needs `send_messages` and the switch on (`direct_messages_disabled`). The other must be an active member
(`member_not_found`) and not oneself (`invalid_direct`).

Inside, it is a `ChannelRecord` of type text with `DirectA` and `DirectB` set, the lower id first. On the
wire its type is `direct` and `participant_ids` holds the two members.

Its name is reserved: `@dm:` and 32 hex characters of a SHA-256 over both ids. `ChannelNamePolicy` never
accepts a name starting with `@`, so no channel can take it first. The name means nothing to a client,
which shows the other member's name.

### Who can see and use it

Only its two members. `RolePermissionResolver` answers for a direct channel before it looks at any role, so
the owner and administrators get nothing: they cannot list, read, post to or join it, hear of it, or be
pushed its messages. Every audience, the encryption group's roster, key-package claims and pushes ask the
resolver, so all of them follow.

Its members always get `view_channel`. They get `send_messages` (and `attach_files`, if their roles give
it) while all of these hold:

- direct messages are on
- their roles allow posting
- neither has blocked the other

Nobody manages a direct channel, so no one can rename or delete it, or pin in it. Either member can set its
[disappearing-messages timer](messages.md#disappearing-messages).

### Blocking

`BlockMember` stops a member writing to the caller, and the caller to them. It is silent and works both
ways, and the channel stays, readable. Blocking or unblocking sends the pair `channel.updated`, each with
their own permissions, so a composer closes or opens. The one blocked is not told why.

Blocking oneself is `invalid_direct`. `UnblockMember` of a member who is not blocked is not an error.
`ListBlocked` gives the caller's own blocks. They are stored in `raindrop_member_blocks` (migration 7).

### Turning direct messages off

With `channels.allowDirectMessages` off, the capability is not advertised and `OpenDirect` is refused.
Direct channels already made stay readable by their two members, and nobody can post in them.

### Where they differ from other channels

- **Layout.** A direct channel is in no category and has no position. `ArrangeChannels` refuses one
  (`invalid_direct`).
- **Reports.** A [report](messages.md#reporting-an-encrypted-message) from a direct channel goes to holders
  of `administrator`, as every report does, since nobody moderates the channel itself. The reporter chose
  to show them the text.
- **Older apps.** An app that does not know the type `direct` lists it as an unknown type and hides it.
- **Rate limits.** `OpenDirect`, `BlockMember` and `UnblockMember` are in the `changes` class.

## Permissions

Channels own no permission rules. Every check goes through the single `IPermissionResolver` that the roles
subsystem registers (see [Roles & permissions](roles-and-permissions.md#resolving-permissions)). Channels
decide which permission each operation needs, and `ChannelService.ResolveAsync` asks the resolver once and
hands the answer to the type's own service.

| Operation | Permission needed |
|---|---|
| Create a channel | `CreateChannels` |
| Post a message | `SendMessages` |
| Rename a channel, set its topic, arrange channels and categories | `RenameChannels` |
| Delete a channel | `DeleteChannels`. Its plaintext messages are archived first |
| Remove somebody else's message | `ManageMessages` (deleting your *own* needs no permission) |
| Pin a message, set disappearing messages | `ManageMessages` |

Every channel a client is shown carries `your_permissions`, so the client can grey out what the caller
cannot do without guessing at the server's rules. Creating a channel grants its creator nothing extra: a
member who should tidy up after themselves needs a role with the permission.

A channel the caller may not see (no `ViewChannel`) is reported as `channel_not_found` and not as
forbidden, so the API cannot be used to enumerate channels somebody has been kept out of.

## Channel API

All calls are authenticated. `raindrop.v1.ChannelService`:

| RPC | Purpose |
|---|---|
| `ListChannels` | Every channel the caller may see, with `your_permissions` for each, and every category |
| `CreateChannel` | Create a channel of a given type, `text` or `voice`. Needs `CreateChannels` |
| `GetChannel` | One channel, and what the caller may do in it |
| `RenameChannel` | Rename it. Needs `RenameChannels` |
| `SetChannelTopic` | Set or clear a channel's topic. Needs `RenameChannels` |
| `ArrangeChannels` | Put channels and categories in order, and channels in categories. Needs `RenameChannels` |
| `CreateCategory` | Add a category, at the end. Needs `RenameChannels` |
| `RenameCategory` | Rename a category. Needs `RenameChannels` |
| `DeleteCategory` | Remove a category; its channels stay, in none. Needs `RenameChannels` |
| `OpenDirect` | The direct channel with a member, made the first time. Needs `SendMessages` and `channels.allowDirectMessages` |
| `BlockMember` | Stop a member and the caller writing to each other in direct messages |
| `UnblockMember` | Lift a block |
| `ListBlocked` | Whom the caller has blocked |
| `SetDisappearingMessages` | Make messages sent from now on [disappear](messages.md#disappearing-messages) after a day, a week or four weeks, or stop (`seconds` 0). Needs `ManageMessages`, or being a member of a direct channel |
| `DeleteChannel` | Delete it and everything in it. Needs `DeleteChannels`. Plaintext messages are [copied to the archive](messages.md#the-deleted-message-archive) first |

The calls of `TextChannelService` are in [Messages](messages.md#message-api), and those of `VoiceService`
in [Voice](voice.md#voice-api).

### Domain contracts

Defined in [`ChannelContracts.cs`](../RaindropServer/Channels/ChannelContracts.cs). On the wire a channel is
`raindrop.v1.Channel`, its type an open string.

- `ChannelSummary(ChannelId, Type, Name, CreatedBy, CreatedAtUtc, YourPermissions, Position, CategoryId?,
  Topic?, ParticipantIds?, DisappearAfterSeconds?)`. `Type` is `text`, `voice` or `direct`.
  `ParticipantIds` is set only for `direct`. `DisappearAfterSeconds` is set while the channel's messages
  [disappear](messages.md#disappearing-messages).
- `CreateChannelRequest(Type, Name)`
- `ChannelRequest(ChannelId)`
- `RenameChannelRequest(ChannelId, Name)`
- `ChannelListResponse(Channels, Categories?)`: channels in the server's order, with every category.
- `ChannelDeletedResponse(ChannelId, Message)`

### Error codes

These come on top of the [user error codes](users.md#error-codes):

| Area | Codes |
|---|---|
| Channels | `invalid_channel_type`, `channel_type_unsupported`, `invalid_channel_name`, `channel_name_taken`, `channel_not_found`, `wrong_channel_type`, `missing_permission` |
| Layout | `topic_too_long`, `invalid_category_name`, `category_not_found`, `too_many_categories`, `invalid_arrangement` |
| Direct messages | `direct_messages_disabled`, `invalid_direct`, `member_not_found` |
| Disappearing messages | `invalid_disappearing_time` |

Voice adds its own (see [Voice](voice.md#voice-api)).

## Related

- [Messages](messages.md): text channels and their API.
- [Voice](voice.md): voice channels and their API.
- [Events](events.md#channels): `channel.created`, `channel.renamed`, `channel.updated` and
  `channel.deleted` go only to members who can see the channel, the first three with their own
  `your_permissions`. `channel.layout` goes to everyone, with the channels each can see.
  `ChannelService.AudienceFor` is the audience every event about a channel uses, plugins' included.
- [Roles & permissions](roles-and-permissions.md): where every permission check happens.
- The client's [channels feature doc](../../RaindropClient/docs/channels.md).
