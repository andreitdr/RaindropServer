# Messages

How text messages are sent, encrypted, stored, paged, changed, reported and deleted on the server.

- Domain code: [`RaindropServer/Channels/Text/`](../RaindropServer/Channels/Text/).
- Wire surface: `raindrop.v1.TextChannelService`
  ([`text.proto`](../../RaindropProto/raindrop/v1/text.proto)), served by
  [`TextChannelGrpcService`](../RaindropServer.Grpc/Services/CommunityServices.cs).

The channel a message lives in belongs to [Channels](channels.md), and every access check goes through
[Roles & permissions](roles-and-permissions.md).

A message belongs to a channel and is tied to its author's **UUID**. It is not tied to their account,
which may be erased, or to their username, which may change. A client turns the UUID into a display name
with `UserService.LookupUser` (see [Users](users.md)).

## Contents

- [End-to-end encryption](#end-to-end-encryption)
  - [What the server checks](#what-the-server-checks)
  - [Files in a message](#files-in-a-message)
  - [Plaintext messages](#plaintext-messages)
  - [How encrypted messages are stored](#how-encrypted-messages-are-stored)
  - [History on a new device](#history-on-a-new-device)
- [Reporting an encrypted message](#reporting-an-encrypted-message)
  - [The attestation](#the-attestation)
  - [Checking a report](#checking-a-report)
  - [What a report proves](#what-a-report-proves)
  - [Reviewing reports](#reviewing-reports)
  - [Reported files](#reported-files)
- [Edits, reactions and replies](#edits-reactions-and-replies)
  - [Sending an update](#sending-an-update)
  - [Limits](#limits)
  - [Reading updates](#reading-updates)
  - [Removing an update](#removing-an-update)
  - [What clients check](#what-clients-check)
  - [Replies and mentions](#replies-and-mentions)
- [Typing](#typing)
- [Pinned messages](#pinned-messages)
- [Disappearing messages](#disappearing-messages)
  - [Setting the timer](#setting-the-timer)
  - [The sweep](#the-sweep)
- [Deletion is a tombstone](#deletion-is-a-tombstone)
  - [Who may delete what](#who-may-delete-what)
  - [Deleting from the dashboard](#deleting-from-the-dashboard)
- [The deleted-message archive](#the-deleted-message-archive)
  - [The `IMessageDeletionListener` seam](#the-imessagedeletionlistener-seam)
- [History paging](#history-paging)
  - [Page size](#page-size)
  - [Message times](#message-times)
  - [Reading around a message, and forwards](#reading-around-a-message-and-forwards)
- [Message API](#message-api)
  - [Domain contracts](#domain-contracts)
  - [Error codes](#error-codes)
- [Related](#related)

## End-to-end encryption

A member's device encrypts each message for the channel's MLS group (see [E2EE](e2ee.md)) and posts the
ciphertext with `SendEncryptedMessage`. The server stores and relays it without being able to read it.

An encrypted `ChannelMessage` has no `Content`. It carries `Ciphertext`, `Epoch` and `SenderDeviceId`,
which are null on a plaintext message.

### What the server checks

`EncryptedMessageGate` checks what is visible from outside the ciphertext:

| Check | Refused with |
|---|---|
| The author has `SendMessages`, as for any post | `missing_permission` |
| The session is bound to one of the author's devices | `device_required` |
| The ciphertext is not empty and is at most `MaximumEncryptedMessageBytes` (64 KiB) | `message_too_long` |
| It is an MLS application message (`PrivateMessage`) | `invalid_mls_message` |
| It is for this channel's group, in the group's current generation | `wrong_group` |
| The channel has an encryption group | `group_not_found` |
| Neither the account nor the device is banned from the group | `not_allowed_in_group` |
| It was sent in the group's current epoch or one of the last `MaximumPastEpochs` (2) | `stale_epoch` |

After `stale_epoch` the client catches up with the group and encrypts the message again.

### Files in a message

`SendEncryptedMessage` takes optional `attachment_ids`: finished uploads that the caller made for this
channel. They are claimed for the message before it is stored (see [Attachments](attachments.md)).

The message then carries `attachments`, each with `attachment_id`, `kind`, `extension`,
`ciphertext_size` and `ciphertext_sha256`, both in history and in `message.created`. The list is absent
for a message without files and for a deleted one. The files' names, types and keys are inside the
ciphertext. The plaintext `SendMessage` cannot carry files.

### Plaintext messages

Posting plaintext is off by default (`channels.allowPlaintextMessages`, see
[Configuration](configuration.md#channels)). `SendMessage` answers `encryption_required` unless an owner
turns it back on for clients that cannot encrypt.

Messages from before the switch to encryption stay plaintext, and clients mark them as not end-to-end
encrypted. The owner console's `purge-plaintext`, which asks for `yes` first, deletes all of them and the
whole [deleted-message archive](#the-deleted-message-archive). That is everything the server could read.

### How encrypted messages are stored

Encrypted messages live in `raindrop_encrypted_messages`, a table of their own, so existing databases
gained it without an `ALTER`. `RelationalTextMessageStore` routes each record by
`TextMessageRecord.IsEncrypted` and merges both tables when it reads history. Both are ordered by the
same `(sent_at, message_id)` cursor, so paging stays exact across old plaintext and new ciphertext.

Deletion leaves a [tombstone](#deletion-is-a-tombstone), as it does for plaintext: the ciphertext is
nulled, `deleted_at` and `deleted_by` are set, and the row stays. Nothing is archived, because the server
never had the text; `ArchivingMessageDeletionListener` skips a message with no `Content`.

### History on a new device

A device can decrypt only what was sent after it joined the channel's group, and it keeps the plaintext in
its own encrypted store. Nobody, the server included, can give a new device the keys to older messages.
Another of the person's own devices can hand it the plaintext it holds, directly and without the server
([Device sync](../../RaindropClient/docs/device-sync.md)).

## Reporting an encrypted message

The server cannot read an encrypted message, so a report has to bring the text with it and prove who
wrote it. `MessageReportService` handles this.

### The attestation

When a device sends a message it signs an *attestation* with its Ed25519 device key and puts it inside
the encrypted payload (`a`). The signature covers, in this order:

1. `"raindrop/message-attestation/v1\n"`
2. the channel id, in lower case
3. the client message id
4. the client's send time in ms (8 bytes, big-endian)
5. the type
6. the body

Each text field after the first is written as a 4-byte big-endian length and then its UTF-8.

A message with files is attested under `"raindrop/message-attestation/v2\n"`. It has the v1 fields, then
a 4-byte big-endian count of files and, for each file in the message's order, its id (lower case, as a
length-prefixed field) and the 32 bytes of its ciphertext's SHA-256. A report sends these in
`attested_files`, with the ids exactly as the payload has them, because that text is what was signed.

Clients check the attestation too. They hide a text, files or edit payload that could not be reported, so
a modified app cannot post messages that nobody can report
([RaindropClient](../../RaindropClient/docs/messages-chat.md#encryption)). A new way of
attesting therefore needs a new payload type.

### Checking a report

A member who reports a message (`ReportMessage`) reveals the signed fields and the attestation. The
server recomputes the bytes and verifies the signature against the key of the device the stored message
came from (`SenderDeviceId`, in `raindrop_devices`). A device revoked since then still counts, because it
held that key when it wrote. A reporter can therefore reveal a message but cannot invent one or change its
words (`invalid_attestation`).

The text may be as long as an encrypted message (`MaximumEncryptedMessageBytes`, counted in UTF-8 bytes),
which is more than `MaximumMessageLength` allows. A NUL character is stored as U+FFFD, since PostgreSQL
cannot store it. The attestation is checked against the text as sent.

**A second key for the device.** An account can certify two keys for one device id and join a group with
the one the server does not know. If the registered key does not verify the attestation, the server tries
the key in the report's `sender_certificate`, the certificate the encryption proved. It accepts that key
only when all of these hold:

- the certificate parses and its signature verifies
- it names the message's (or edit's) author and sending device
- it is under the same identity key as the certificate registered for that device

Otherwise the report is `invalid_attestation`.

**An edit** is reported with its `update_id`. The attestation is then the edit's, checked against the
device that sent the edit or the certificate presented for it. An update that is not by the message's
author, or that belongs to another message, is `update_not_found`.

### What a report proves

A report proves authorship: that device wrote those words in that channel. It does not tie them to the
exact stored ciphertext, which only group members can decrypt. A reporter could present a different
message that the same device really sent in the same channel. File names, mentions and the reply target
are not covered.

### Reviewing reports

Accepted reports are stored in `raindrop_message_reports`. That table is the only place the server holds
the text of encrypted messages, and it holds only what a member chose to reveal.

Reports are for administrators only. `manage_messages` alone does not open them. `ListReports` and
`ResolveReport` need `administrator` (the owner role included), checked server-wide whatever channel the
message was in, and before anything else.

| Where | What it does |
|---|---|
| `message.reported` | Event to every member with `administrator` when a report is made |
| `ListReports` | Lists them, newest reported first |
| `ResolveReport` | Resolves, dismisses or reopens one |
| `message.report_updated` | Event to the same members when a report's status or note changes |
| Console | `reports` shows the latest 20 open ones and `reports all` the latest 20 of any status; `report-resolve` and `report-dismiss` close one |
| [Dashboard](dashboard.md#reported-messages) | Has a page for them |

**Status** (capability `moderation.reports.v1`, always advertised). A report is open, resolved or
dismissed, stored as the names `open`, `resolved` and `dismissed`. A report from before the capability is
open.

- Resolving or dismissing records who closed it (`resolved_by`), when (`resolved_at`) and an optional
  note of at most 500 characters (`invalid_reason` beyond that). `resolved_by` is absent when the owner
  closed it at the console or the dashboard.
- Reopening clears all three, and ignores a note.
- Setting the status and note a report already has changes nothing and sends no event.
- A status the server does not know is `invalid_report_status`, and an unknown report is
  `report_not_found`.

**Listing.** `ListReports` with no `channel_id` covers every channel, direct channels included. With one,
the caller must also be able to see that channel, so somebody else's direct channel is
`channel_not_found`. `statuses` filters (empty means all). Pages go through `before`, `limit` and
`next_cursor`, a `MessageCursor` over the reported time and report id. A page has 50 reports by default
and at most 200, the channel history page sizes, and is cut short to fit 384 KiB like a message page.
Report times are cut to the microsecond so that the cursor is exact.

### Reported files

**Which files go with the words.** The report gets the message's files when the attestation names at least
one of them, or when the words are an edit's. Otherwise it is accepted without files, since the
attestation may be a genuine one of another message, whose words must not be shown with these files.
Names that match nothing (another id, or no id at all) and hashes that differ are ignored, so an author
cannot block a report by naming a bogus file.

**Revealing the keys** (capability `moderation.report_files.v1`, always advertised,
`ServerIdentity.ReportFilesCapability`). The reporter can send the 32-byte keys of the message's files
and thumbnails in `revealed_files`, with an edit's report too.

- A key of another length is `invalid_attachment`.
- An id the message does not carry is ignored, again so that it cannot block a report.
- A message with files and no caption is reported with an empty `body`. Any other empty body is
  `invalid_message`.
- The keys need no attestation, because a wrong one fails to open the file.

**What is kept.** `raindrop_report_files` has a row for each of those files (`MessageReport.files`): id,
kind, extension, ciphertext size and hash, copied from the server's own records, and the key if one was
sent. There is no file name, because nothing proves one.

**Opening a file.** `Download` with `report_id` needs `administrator` (`missing_permission` otherwise) and
does not need sight of the channel, so it works for direct messages, deleted messages and deleted channels
(`MessageReportService.RequireFileAsync`, then `AttachmentService.OpenForReportAsync`). A file that is not
in that report, or whose key is gone, is `attachment_not_found`.

**How long it is kept.** While a report holds a file's key, the attachment maintenance pass keeps the
file, even after its message or channel is deleted or the message has disappeared. `ReportFileKeySweeper`,
a hosted service that runs at startup and every hour, erases the keys of reports closed more than 7 days
ago (`MessageReportService.FileRetention`). The time counts from when the report was last closed or its
note changed, and reopening it before then keeps the keys. The next maintenance pass removes the file if
its message is gone.

**What this exposes.** The server never decrypts a file. Until the key is erased, though, whoever runs the
server could technically decrypt a reported file, just as they can already read reported text.

## Edits, reactions and replies

An edit or a reaction is a *message update*. It is encrypted like a message: an MLS application message in
the channel's group, whose `MessagePayload` has type `edit` or `reaction`. It is stored apart, in
`raindrop_message_updates`, tied to the message it changes.

The separate path exists because an accepted message is pushed, marks the channel unread and takes a slot
in history. An update does none of that and moves no read marker.

The server cannot tell an edit from a reaction, or read either. It learns who updated which message, and
when.

### Sending an update

`SendMessageUpdate(message_id, update)` needs `SendMessages`, a session bound to a device and the
capability `messages.updates.v1`. `MessageUpdateService` runs the same
[ciphertext checks](#what-the-server-checks) as for a message, stores the update and sends
`message.updated` to everyone who can see the channel. Updates to a message apply in the order the server
accepted them (`sent_at`).

### Limits

| Limit | For the message's author | For everybody else |
|---|---|---|
| Updates by one member to one message | 30 | 30 |
| Updates to one message together | their own 30 | 100 |
| Ciphertext per message | 256 KiB | another 256 KiB, shared |

The author is counted apart so that others cannot use up the room an edit needs. Past a limit the answer
is `too_many_updates`. `SendMessageUpdate` and `DeleteMessageUpdate` are in the `messages` rate-limit
class.

### Reading updates

History carries each message's updates in `ChannelMessage.updates`, oldest first, and none for a deleted
message. In events the field is empty.

A device that was away reads the channel's updates with `ListMessageUpdates`, newest page first, by the
same kind of cursor as history. Each update uses up one of its sender's MLS message keys, so the device
has to decrypt them in order together with the messages it missed, not afterwards.

### Removing an update

`DeleteMessageUpdate(update_id)` takes back your own update always, and anyone else's with
`ManageMessages`. Nothing of it is kept: unlike a message, an update leaves no tombstone. `changed` is
false when it was already gone. Others get `message.update_removed`.

Deleting a message or its channel removes its updates (`MessageUpdateDeletionListener`), and so does
`purge-plaintext`.

### What clients check

The server cannot tell whether an update is honest, so clients check it themselves. A client honours an
edit only if:

- the encryption proves that its sender is the message's author
- the encrypted `target_message_id` is the message the update is attached to, so the server cannot move
  an edit to another message
- the edit is properly attested

A reaction must be exactly one grapheme.

### Replies and mentions

A **reply** is an ordinary text or files message whose encrypted payload carries `target_message_id`. The
server knows nothing of it, and an older app shows it as a normal message.

A **mention** works the same way: the encrypted payload lists `mentions` (a user id and where in the
body). The server is deliberately never told who is mentioned, so a push, which it writes, cannot say
"mentioned you", and a muted channel stays quiet. There is no `@everyone`, because the server could not
enforce who may use it. See [RaindropClient's messages doc](../../RaindropClient/docs/messages-chat.md#what-can-be-done-to-a-message).

## Typing

`NotifyTyping(channel_id)` says that the caller is writing. It needs `SendMessages` in a text channel and
the capability `typing.v1`. `TypingService` sends a `typing` event (`TypingEvent`: channel and user id) to
everybody else who can see the channel.

Nothing is stored, and nothing says that they stopped: clients take it as true for a few seconds each
time. At most one call per member per second is passed on. Closer ones are ignored, not refused.

It is a unary call and not a frame on the event stream, because client actions stay unary and an older
server ends a stream that sends it a frame it does not know.

## Pinned messages

A moderator can pin a message to its channel so that everyone can find it again. The capability is
`messages.pins.v1`, always advertised.

- `PinMessage(message_id)` and `UnpinMessage(message_id)` need `ManageMessages` in the channel. Both are
  in the `messages` rate-limit class.
- `ListPins(channel_id)` needs only that the caller can see the channel. It returns the most recently
  pinned first, each with its message as history gives it.

The server sees which message is pinned but not what it says. A pin is a row in `raindrop_message_pins`
(message, channel, who pinned it, when). The message stays encrypted, and a client decrypts the pinned
messages itself.

A channel can have at most 50 pins, and the 51st is refused with `too_many_pins`. Pinning a message that
is already pinned changes nothing and returns the pin it has. Unpinning one that is not pinned is not an
error (`changed` is false).

Deleting a message unpins it, and deleting its channel removes the channel's pins
(`MessagePinDeletionListener`). `ServerCli`'s `purge-plaintext` removes pins along with the messages it
deletes.

Changes send `pins.updated`, with all of the channel's pins, to everyone who can see the channel.

## Disappearing messages

A text or direct channel can make its messages go a while after they are sent. The capability is
`messages.disappearing.v1` (`DisappearingMessagesCapability`, always advertised), and
`DisappearingMessageService` does the work.

This is not a promise that a message is gone everywhere. A member can still copy or screenshot it, or keep
a client that never erases it.

### Setting the timer

`SetDisappearingMessages(channel_id, seconds)`, on `ChannelService`, takes 86400 (a day), 604800 (a week)
or 2419200 (four weeks), and 0 to turn it off. Anything else is `invalid_disappearing_time`. It needs
`ManageMessages` in the channel or, in a direct channel, being one of its two members. The call is in the
`changes` rate-limit class, and it sends `channel.updated` to everyone who can see the channel.

**Only messages sent afterwards are affected.** The timer is the channel's `disappear_after_seconds`
(`ChannelSummary.DisappearAfterSeconds`). `TextChannelService.SendEncryptedAsync` stamps each new message
with its own `expires_at` (`TextMessageRecord.ExpiresAtUtc`, `ChannelMessage.ExpiresAtUtc`), so changing
or clearing the timer never touches messages already sent. An edit or reaction copies the expiry of its
message (`MessageUpdateRecord.ExpiresAtUtc`).

**Only encrypted messages can disappear.** Deleted plaintext is
[archived](#the-deleted-message-archive) for the owner, so while a timer is on `SendMessage` is refused
with `encryption_required`, whatever `allowPlaintextMessages` says.

### The sweep

`DisappearingMessageSweeper`, a hosted service, runs every 30 seconds and takes up to 200 expired messages
at a time (`ITextMessageStore.FindExpiredAsync`).

1. For each message it runs every [`IMessageDeletionListener`](#the-imessagedeletionlistener-seam). The
   updates, files and pin go (a pin sends `pins.updated`), and the archive skips encrypted messages.
2. `RemoveAsync` then deletes the rows for good. No tombstone is left, and a message that was already a
   tombstone goes too.

No event tells clients that a message went. Each client reads `expires_at` and erases its own copy by its
own clock.

**Reports are kept.** A report about a message stays in `raindrop_message_reports` after the message goes,
because the reporter revealed the text to the administrators on purpose. Files whose keys they revealed
stay too (see [Reported files](#reported-files)).

Migration 0009 adds `expires_at` (indexed on `raindrop_encrypted_messages`) and the channel's
`disappear_after_seconds`; see [Database modules](database-modules.md#schema-migrations).

## Deletion is a tombstone

Deleting a message keeps the row. The text is nulled and `deleted_at` and `deleted_by` are set, so the
message stays in place and the client renders it as "message deleted". Erased user accounts work the same
way (see [Users](users.md)): nobody can remove the tie between a message and a UUID. Keeping the row also
keeps history paging exact, because the row a client's cursor points at cannot vanish mid-page.

Deleting a message that is already deleted is not an error.

Deleting a **channel** does remove its messages. The owning `IChannelModule` does that just before the
channel row itself is deleted (see [Channels](channels.md#ichannelmodule)).

### Who may delete what

- **Your own message**, always. No permission is involved, neither `ManageMessages` nor `SendMessages`, so
  a member whose roles grant almost nothing can still take back what they said. They must still be able to
  *see* the channel; one they cannot see answers `channel_not_found`.
- **Someone else's message** needs `ManageMessages` (see [Channels](channels.md#permissions)). Having
  created the channel counts for nothing.

### Deleting from the dashboard

The owner's [dashboard](dashboard.md#reported-messages) deletes a reported message through
`TextChannelService.DeleteFromConsoleAsync(messageId)`, with no permission check. It runs the same
listeners and sends the same `message.deleted` event, but `MessageDeletion.DeletedBy` is `Guid.Empty` and
the stored and sent `deleted_by` is null. It refuses a direct channel's message (`missing_permission`).

## The deleted-message archive

Nulling a plaintext message destroys its text, so the original is first copied into
`raindrop_deleted_messages`, with the channel's id and name, who wrote it, who deleted it, when, and why.
This happens for a single deleted message and for every message in a channel that is deleted. `reason` is
`message_deleted` or `channel_deleted`; it is an open string, so a plugin may add its own.

- **Only the server owner can read it, in the database.** No call reads it, no permission grants it, no
  event carries it and no client is sent it. A deleted message stays invisible in every client.
- **It is not erasure.** Deleting a message hides it from everybody but the owner. The copy also outlives
  its author's account: an [erased user](users.md) leaves their archived messages behind, tied to the same
  UUID as the live ones. There is no retention sweeper on the archive yet. Clients are expected to say so
  when they ask somebody to confirm a delete.
- **A delete fails rather than lose the copy.** The copy is written first. If that fails, the delete is
  refused with nothing changed and nothing published. A failure part-way can leave a preserved copy of a
  message that is still there, never a deleted message with no copy. Retrying the delete does not
  duplicate the copy, because the message id is the table's key and the insert skips what is already
  there.
- **Only text that still exists is copied.** Messages deleted before the archive existed lost their text
  and cannot be recovered. When a channel is deleted, its already-deleted messages are skipped: their text
  was preserved, or lost, when they were deleted.

### The `IMessageDeletionListener` seam

The copy is made by the default listener, `ArchivingMessageDeletionListener`, behind a public interface,
[`IMessageDeletionListener`](../RaindropServer/Channels/Text/IMessageDeletionListener.cs). A plugin can
add another implementation to forward deleted messages elsewhere, alert a moderator, and so on. Register
it with `TryAddEnumerable`, so that it runs beside the default and does not replace it:

```csharp
public interface IMessageDeletionListener
{
    Task OnMessageDeletingAsync(MessageDeletion deletion, CancellationToken ct);          // one message, content still intact
    Task OnChannelMessagesDeletingAsync(ChannelDeletion deletion, CancellationToken ct); // a whole channel, before its messages go
}
```

Both methods have a do-nothing default, so a listener implements only what it wants. The server's own
listeners for message updates, pins and [attachments](attachments.md#deletion-and-cleanup) use the same
interface.

Listeners run **before** the text is destroyed. A listener that throws **stops the deletion**, unlike an
[`IRegistrationListener`](users.md), so that no text is lost without a copy. Listeners must therefore be
idempotent, since a failed delete is retried from the start.

The channel hook is called by `TextChannelModule` and not by the shared `ChannelService`, so the shared
channel code does not need to know what a message is.

The default archive sits behind
[`IDeletedMessageStore`](../RaindropServer/Channels/Text/IDeletedMessageStore.cs), with one implementation
per database module like every other store.

## History paging

History is paged **backwards, newest page first**, through an opaque cursor
([`MessageCursor.cs`](../RaindropServer/Channels/Text/MessageCursor.cs)). Each page arrives in
**chronological order**, the order it is rendered in. `next_cursor` leads further into the past and is
absent at the beginning of the channel.

The cursor is a `(sent_at, message_id)` pair. Two messages can share a timestamp, and the id breaks the
tie, so a page boundary always falls between two specific rows and paging can neither repeat nor skip a
message.

### Page size

`limit` defaults to the server's configured page size and is capped at its configured maximum (see
[Configuration](configuration.md#channels)).

A page is also cut by size. gRPC refuses a response over 1 MiB, so a page stops once its messages and
their updates reach a 384 KiB budget (`MessagePage`), even when fewer than `limit` messages fit.
`next_cursor` then points just past the last one returned. A client should follow cursors and not count
messages. The same budget applies to `ListMessageUpdates`.

### Message times

Message times are cut to the microsecond when the message is accepted. That is the finest a time survives
in every supported database, since PostgreSQL keeps no more. A message's `sent_at` therefore reads back
from SQLite, PostgreSQL and SQL Server exactly as its `message.created` event sent it. Cursors and
[read markers](notifications.md#read-markers) are compared against both, and would disagree otherwise.

### Reading around a message, and forwards

A client that opens a message older than the newest page, from a notification for example, needs the
messages around it and then a way back to the present. Two more request fields do that, advertised by the
capability `history.around.v1`:

- `around_message_id` returns a page centred on that message and including it, with about half the page
  before it and half after. A message that is not in this channel is `message_not_found`.
- `after` is a cursor, and returns the page of messages after it. The page before the cursor's message
  always exists, so `next_cursor` is present whenever the page has messages.

A page read either way arrives in chronological order. It carries `next_cursor` for the past and
`newer_cursor` for the present. `newer_cursor` is the last message's cursor, and is absent once the newest
message is in the page. Pass it back as `after` until it is absent.

`before`, `around_message_id` and `after` are exclusive: asking for two at once is `invalid_payload`. The
reading is `TextChannelService.ReadAroundAsync`, over `ITextMessageStore.ReadHistoryAfterAsync`.

## Message API

All calls are authenticated. `raindrop.v1.TextChannelService`:

| RPC | Purpose |
|---|---|
| `SendEncryptedMessage` | Post an [encrypted message](#end-to-end-encryption) (`channel_id`, `message`, `attachment_ids`). Needs `SendMessages` and a bound session, and `AttachFiles` to carry files |
| `SendMessage` | Post a plaintext message. Refused with `encryption_required` unless `allowPlaintextMessages` |
| `GetHistory` | One page of [history](#history-paging), newest page first; follow `next_cursor`. `around_message_id` or `after` read around a message or forwards |
| `DeleteMessage` | Delete a message: your own always, anyone else's with `ManageMessages` |
| `SendMessageUpdate` | [Edit a message or react to it](#edits-reactions-and-replies) (`message_id`, `update`), encrypted. Needs `SendMessages`, a bound session and `messages.updates.v1` |
| `DeleteMessageUpdate` | Take an update back: your own always, anyone else's with `ManageMessages`. Answers `changed` |
| `ListMessageUpdates` | A channel's updates by time, newest page first, for a device that was away |
| `NotifyTyping` | Say you are [writing](#typing) in the channel (`channel_id`). Needs `SendMessages` and `typing.v1` |
| `PinMessage` | [Pin](#pinned-messages) a message to its channel (`message_id`). Needs `ManageMessages` and `messages.pins.v1`; at most 50 per channel |
| `UnpinMessage` | Unpin it. Needs `ManageMessages`; `changed` says whether it was pinned |
| `ListPins` | A channel's pins, most recently pinned first, each with its message |
| `ReportMessage` | [Report](#reporting-an-encrypted-message) an encrypted message; fields below |
| `ListReports` | [Reports](#reviewing-reports), newest reported first and paged (`channel_id`, `statuses`, `before`, `limit`). Needs `Administrator` |
| `ResolveReport` | Close a report as resolved or dismissed with an optional note, or reopen it (`report_id`, `status`, `note`). Returns the `report`. Needs `Administrator` and `moderation.reports.v1`; rate-limit class `changes` |

`ReportMessage` takes:

| Field | What it holds |
|---|---|
| `message_id` | The message being reported |
| `body`, `client_message_id`, `client_sent_at_unix_ms`, `type` | What the author's device signed |
| `attestation` | Its signature |
| `sender_certificate` | Optional: the sender's device certificate, as the encryption proved it |
| `reason` | Optional, at most 500 characters |
| `attested_files` | For a message with files. Its presence, even empty, is what makes the attestation a v2 one |
| `update_id` | When the text is an edit's |
| `revealed_files` | The files' keys (`moderation.report_files.v1`) |

`SetDisappearingMessages` is in the [Channel API](channels.md#channel-api).

### Domain contracts

Defined in
[`TextChannelContracts.cs`](../RaindropServer/Channels/Text/TextChannelContracts.cs):

- `ChannelMessage(MessageId, ChannelId, AuthorId, Content?, SentAtUtc, Deleted, DeletedAtUtc?, DeletedBy?,
  Ciphertext?, Epoch?, SenderDeviceId?, Attachments?, Updates?, ExpiresAtUtc?)`. `Content` is null once
  deleted, and always for an encrypted message, which carries `Ciphertext` (null once deleted), `Epoch`
  and `SenderDeviceId`. A client renders the tombstone from `Deleted`. `Attachments` is a list of
  `MessageAttachment(AttachmentId, Kind, Extension, CiphertextSize, CiphertextSha256?)`.
- `SendEncryptedMessageRequest(ChannelId, Message, AttachmentIds?)`. `Message` is the MLS ciphertext, and
  `AttachmentIds` are the finished uploads it carries.
- `SendMessageRequest(ChannelId, Content)`
- `MessageHistoryRequest(ChannelId, Before?, Limit?, AroundMessageId?, After?)`. `Before` is the previous
  page's `NextCursor`, or omitted for the newest messages. `After` is a `NewerCursor`.
- `DeleteMessageRequest(MessageId)`
- `MessageHistoryResponse(ChannelId, Messages, NextCursor?, NewerCursor?)`

### Error codes

These come on top of the [channel error codes](channels.md#error-codes):

| Area | Codes |
|---|---|
| Messages and history | `invalid_message`, `message_too_long`, `message_not_found`, `invalid_cursor`, `invalid_payload` |
| Encryption | `encryption_required`, `device_required`, `invalid_mls_message`, `wrong_group`, `group_not_found`, `not_allowed_in_group`, `stale_epoch` |
| Reports | `not_encrypted`, `invalid_attestation`, `invalid_reason`, `invalid_attachment` (a revealed key of the wrong length), `report_not_found`, `invalid_report_status` |
| Updates | `too_many_updates`, `update_not_found` |
| Pins | `too_many_pins` |
| Disappearing messages | `invalid_disappearing_time` |

A message carrying files can also be refused with these
[attachment error codes](attachments.md#attachment-api): `attachments_disabled`, `too_many_attachments`,
`attachment_not_found`, `attachment_already_sent`, `upload_incomplete`, `invalid_attachment`.

## Related

- [Channels](channels.md): the container messages live in, and where `IChannelModule` deletes them.
- [Database modules](database-modules.md): the `raindrop_deleted_messages` table.
- [Notifications](notifications.md): unread state, which compares read markers with message positions.
- [Events](events.md#messages): `message.created`, `message.deleted` (the tombstone), `message.updated` and
  `message.update_removed` are pushed to every member who can see the channel, so a connected client need
  not poll history.
- The client's [messages & chat doc](../../RaindropClient/docs/messages-chat.md): following the event
  stream, optimistic send and its echo, and how tombstones are rendered.
