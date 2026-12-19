# Channels

Domain code: [`RaindropServer/Channels/`](../RaindropServer/Channels/), with
[`Channels/Text/`](../RaindropServer/Channels/Text/) and [`Channels/Voice/`](../RaindropServer/Channels/Voice/)
for what's specific to each type. Wire surface: `raindrop.v1.ChannelService`
([`channels.proto`](../../RaindropProto/raindrop/v1/channels.proto)) for the shared lifecycle, with
`TextChannelService` and `VoiceService` for each type, all in
[`RaindropServer.Grpc/Services/`](../RaindropServer.Grpc/Services/CommunityServices.cs).

Channels are how members talk to each other. There are two kinds, and the split runs all the way down
the code:

- **Text channels** — messages in chronological order. **Implemented.**
- **Voice channels** — a group call with camera video and screen sharing. **Implemented**, with the
  audio carried by a LiveKit sidecar; see [Voice](voice.md). On a server with no media server
  configured they can still be created, but joining one is refused with `voice_unavailable`.

A third kind appears on the wire, the **direct** channel (see [Direct messages](#direct-messages)). Inside it
is a text channel.

## Shared vs. per-type code

`RaindropServer/Channels/` holds what every channel has in common: the record
([`ChannelRecord.cs`](../RaindropServer/Channels/ChannelRecord.cs)), the name policy
([`ChannelNamePolicy.cs`](../RaindropServer/Channels/ChannelNamePolicy.cs)), the type enum
([`ChannelType.cs`](../RaindropServer/Channels/ChannelType.cs)), and
[`ChannelService`](../RaindropServer/Channels/ChannelService.cs) for the lifecycle: create, list, get,
rename, delete. [`ChannelLayoutService`](../RaindropServer/Channels/ChannelLayout.cs) holds the
[order, categories and topics](#order-categories-and-topics).

`RaindropServer/Channels/Text/` holds everything true only of text channels — see
[Messages](messages.md). `RaindropServer/Channels/Voice/` holds everything true only of voice
channels — see [Voice](voice.md) — and was added without touching `ChannelService`.

### `IChannelModule`

What keeps the shared half from growing a `switch` over channel type is
[`IChannelModule`](../RaindropServer/Channels/IChannelModule.cs): one small registration per kind of
channel, saying which `ChannelType` it implements and how to delete what a channel of that type holds.

`ChannelService` refuses to create a type that no module claims — the single line of defence that
keeps a channel type from appearing before the code that runs it exists — and calls the owning
module when a channel is deleted, so the shared service never has to learn what a "message" even is.
Adding a new channel type means adding a module and its own service, not editing `ChannelService`.

The module is handed the whole [`ChannelDeletion`](../RaindropServer/Channels/ChannelDeletion.cs) — the
channel record, who is deleting it and when — rather than just an id, so it can preserve what it is about to
destroy while the channel's name still exists to describe it. `TextChannelModule` uses that to run the
[`IMessageDeletionListener`](messages.md#imessagedeletionlistener--the-seam)s (which is how the messages in
a deleted channel end up in the [deleted-message archive](messages.md#the-deleted-message-archive)) and
only then delete them.

Registered modules today (see [gRPC services & DI wiring](grpc-services.md#addraindropchannelsconfigure)):
`TextChannelModule`, and `VoiceChannelModule` (registered by `AddRaindropVoice`, whether or not a media
server is configured, so voice channels can always be deleted). Deleting a voice channel ends its call,
best-effort against the media server — an outage there must not block the delete.

Deliberately, a module depends on stores rather than on its type's service: every module is a
dependency of `ChannelService`, which each type's service depends on in turn. The audience helper a
module needs for its events is `ChannelAudience.For(resolver, channel)`, the static that
`ChannelService.AudienceFor` itself delegates to.

## Naming

Channel names are unique per server, on a lower-cased `name_normalized` column with a unique index —
`#general` means one place to everybody. Same rule, same reasoning, and nearly the same policy class
([`ChannelNamePolicy`](../RaindropServer/Channels/ChannelNamePolicy.cs)) as usernames
(see [Users](users.md)).

## Order, categories and topics

A server's channels have an order, can be grouped under categories, and can each have a topic. Capability
`channels.layout.v1`, always advertised. The server can read all of it, like channel names.

- **Order.** `ListChannels` returns the channels in no category first, then each category's channels in the
  categories' order. Within each group the order is by `position`, then name. A new channel goes at the end
  of those in no category. A server without the capability returns no categories and orders by name.
- **Categories.** A category has an id, a name and a `position`. Every member sees every category, whatever
  channels they can see. A server has at most 50, and names are 1 to 64 characters with no control
  characters (`invalid_category_name`, `too_many_categories`). Deleting a category leaves its channels in
  no category. Names need not be unique.
- **Topics.** At most 1024 characters. Control characters, line breaks included, become spaces, and an
  empty topic clears it (`topic_too_long`).
- **Arranging.** `ArrangeChannels` takes channel placements (channel, category or none, position) and
  category placements (category, position). Only what is named moves. At most 500 of each per call, no
  channel or category named twice, positions 0 to 100000 (`invalid_arrangement`). An unknown category is
  `category_not_found`. The change is all or nothing.
- **Permission.** All five calls (`SetChannelTopic`, `ArrangeChannels`, `CreateCategory`,
  `RenameCategory`, `DeleteCategory`) need `RenameChannels`, server-wide. There is no permission of its
  own. They use the `changes` rate-limit class.
- **Events.** A topic change sends `channel.updated` (the channel, with the recipient's own permissions).
  Every other change sends `channel.layout`, built per recipient: all categories, and the placements of the
  channels that member can see.
- **Storage.** `raindrop_channels` gained `sort_order`, `category_id` and `topic`, and
  `raindrop_channel_categories` holds the categories (migration 6). `RelationalChannelStore.UpdateAsync`
  writes only the name and topic; order and category are written by `IChannelLayoutStore`.

## Direct messages

A direct channel is a text channel between two members, and nobody else. Capability `channels.direct.v1`,
advertised only while `channels.allowDirectMessages` is on (the default). Code:
[`Channels/DirectMessages.cs`](../RaindropServer/Channels/DirectMessages.cs).

- **One per pair.** `OpenDirect` makes it the first time and returns the same one after. Inside it is a
  `ChannelRecord` of type text with `DirectA` and `DirectB` set (the lower id first). On the wire its type is
  `direct` and `participant_ids` holds the two members.
- **Its name.** Reserved: `@dm:` and 32 hex characters of a SHA-256 over both ids. `ChannelNamePolicy` can
  never produce a name starting with `@`, so no channel can take it first. It means nothing to a client, which
  shows the other member's name.
- **Opening.** Needs `send_messages` and the switch on (`direct_messages_disabled`). The other must be an
  active member (`member_not_found`), and not oneself (`invalid_direct`). If both open it at once, one wins
  and both get the same channel.
- **Who sees it.** Only its two members. `RolePermissionResolver` answers for a direct channel before any
  role, so the owner and administrators get nothing: they cannot list, read, post to or join it, hear of it,
  or be pushed its messages. Every audience, the encryption group's roster, key-package claims and pushes ask
  the resolver, so all of them follow. Its members always get `view_channel`, and `send_messages` (and
  `attach_files`, if their roles give it) while direct messages are on, their roles allow posting and neither
  has blocked the other. Nobody manages it, so no one can rename or delete it, or pin in it.
- **Blocking.** `BlockMember` stops a member writing to the caller, and the caller to them. It is silent and
  works both ways, and the channel stays, readable. Blocking or unblocking sends the pair `channel.updated`,
  each with their own permissions, so a composer closes or opens; the one blocked is not told why.
  `UnblockMember` of a member not blocked is not an error. `ListBlocked` gives the caller's own blocks.
  They are stored in `raindrop_member_blocks` (migration 7).
- **Turning it off.** With `channels.allowDirectMessages` off, the capability is not advertised and
  `OpenDirect` is refused. Direct channels already made stay readable by their two members, and nobody can
  post in them.
- **Outside the layout.** A direct channel is in no category and has no position. `ArrangeChannels` refuses
  one (`invalid_direct`).
- **Reports.** A report from a direct channel goes to holders of `administrator`, as every report does, since nobody
  moderates the channel itself. The reporter chose to show them the text.
- **What the server knows.** Who talks to whom, and when. Never what: the messages are end-to-end encrypted
  like any other.
- **Older apps.** An app that does not know the type `direct` lists it as an unknown type and hides it.
- **Rate limits.** `OpenDirect`, `BlockMember` and `UnblockMember` use the `changes` class.

## Permissions

Channels own no permission rules of their own: every check goes through the single
`IPermissionResolver` that the roles subsystem registers — see
[Roles & permissions](roles-and-permissions.md#resolving-permissions). What channels contribute is
*which* permission each operation needs, and the fact that `ChannelService.ResolveAsync` asks the
resolver once and hands the answer down to the type's own service:

| Operation | Permission needed |
|---|---|
| Post a message | `SendMessages` |
| Rename a channel, set its topic, arrange channels and categories | `RenameChannels` |
| Delete a channel | `DeleteChannels` — its messages are archived first |
| Remove somebody else's message | `ManageMessages` (deleting your *own* needs no permission) |

Every channel a client is shown carries `yourPermissions`, so the client can grey out what the caller
cannot do rather than guessing at the server's rules. Creating a channel grants its creator nothing
extra: a member who should tidy up after themselves needs a role with the permission. A channel the caller may not see (no
`ViewChannel`) is reported as `channel_not_found` rather than `403 Forbidden`, so the API cannot be
used to enumerate channels somebody has been kept out of.

## Channel API

All authenticated. `raindrop.v1.ChannelService`:

| RPC | Purpose |
|---|---|
| `ListChannels` | Every channel the caller may see, with `your_permissions` for each |
| `CreateChannel` | Create a channel of a given type: `text` or `voice` |
| `GetChannel` | One channel, and what the caller may do in it |
| `RenameChannel` | Rename it — needs `RenameChannels` |
| `SetChannelTopic` | Set or clear a channel's topic — needs `RenameChannels` |
| `ArrangeChannels` | Put channels and categories in order, and channels in categories — needs `RenameChannels` |
| `CreateCategory` | Add a category, at the end — needs `RenameChannels` |
| `RenameCategory` | Rename a category — needs `RenameChannels` |
| `DeleteCategory` | Remove a category; its channels stay, in none — needs `RenameChannels` |
| `OpenDirect` | The direct channel with a member, made the first time — needs `SendMessages` and `channels.allowDirectMessages` |
| `BlockMember` | Stop a member and the caller writing to each other in direct messages |
| `UnblockMember` | Lift a block |
| `ListBlocked` | Whom the caller has blocked |
| `SetDisappearingMessages` | Make messages sent from now on disappear after a day, a week or four weeks, or stop (`seconds` 0) — needs `ManageMessages`, or being a member of a direct channel; see [Messages](messages.md#disappearing-messages) |
| `DeleteChannel` | Delete it and everything in it — needs `DeleteChannels`. The messages are [copied to the archive](messages.md#the-deleted-message-archive) first |

Messages (`TextChannelService`) are documented in [Messages](messages.md), and calls (`VoiceService`)
in [Voice](voice.md).

### Domain contracts

Defined in [`RaindropServer/Channels/ChannelContracts.cs`](../RaindropServer/Channels/ChannelContracts.cs);
on the wire a channel is `raindrop.v1.Channel`, its type an open string:

- `ChannelSummary(ChannelId, Type, Name, CreatedBy, CreatedAtUtc, YourPermissions, Position, CategoryId?,
  Topic?, ParticipantIds?, DisappearAfterSeconds?)` — `Type` is `text`, `voice` or `direct`; `ParticipantIds` is set only for `direct`;
  `DisappearAfterSeconds` is set while the channel's messages [disappear](messages.md#disappearing-messages).
- `CreateChannelRequest(Type, Name)`
- `ChannelRequest(ChannelId)`
- `RenameChannelRequest(ChannelId, Name)`
- `ChannelListResponse(Channels, Categories?)` — channels in the server's order, with every category.
- `ChannelDeletedResponse(ChannelId, Message)`

### Error codes

On top of the [user error codes](users.md#error-codes): `invalid_channel_type`,
`channel_type_unsupported`, `invalid_channel_name`, `channel_name_taken`, `channel_not_found`,
`wrong_channel_type`, `missing_permission`, and for the layout `topic_too_long`, `invalid_category_name`,
`category_not_found`, `too_many_categories`, `invalid_arrangement`, and for direct messages
`direct_messages_disabled`, `invalid_direct` and `member_not_found`, and `invalid_disappearing_time`. Voice adds its own — see [Voice](voice.md#voice-api).

## Related

- [Messages](messages.md) — the text-channel-specific domain and its API.
- [Voice](voice.md) — the voice-channel-specific domain and its API.
- [Events](events.md) — `channel.created`, `channel.renamed`, `channel.updated` and `channel.deleted`, each sent only to
  members who can see the channel, with their own `yourPermissions` (`channel.layout` goes to everyone, with the channels each can see).
  `ChannelService.AudienceFor` is
  the audience every event about a channel uses, plugins' included.
- [Roles & permissions](roles-and-permissions.md) — where every permission check actually happens.
- The client's [channels feature doc](../../RaindropClient/docs/channels.md).
