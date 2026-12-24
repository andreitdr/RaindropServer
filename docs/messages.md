# Messages

Domain code: [`RaindropServer/Channels/Text/`](../RaindropServer/Channels/Text/). Wire surface:
`raindrop.v1.TextChannelService` ([`text.proto`](../../RaindropProto/raindrop/v1/text.proto)), served by
[`TextChannelGrpcService`](../RaindropServer.Grpc/Services/CommunityServices.cs). Depends on
[Channels](channels.md) for the channel itself and [Roles & permissions](roles-and-permissions.md) for
every access check.

A message belongs to a channel and is tied to the author's **UUID** — never to their account, which
may be erased, and never to their username, which may change. `UserService.LookupUser` (see
[Users](users.md)) is how a client turns that UUID into a display name.

## End-to-end encryption

**Messages are end-to-end encrypted.** A member's device encrypts each message for the channel's MLS
group (see [E2EE](e2ee.md)) and posts the ciphertext to `send-encrypted`. The server stores and relays
it without being able to read it. What it does check is what it can see:

- the message is an MLS application message (`PrivateMessage`) for **this** channel's group
- it was sent in the group's current epoch or one of the last `MaximumPastEpochs` (2); otherwise
  `409 stale_epoch`, and the client catches up and encrypts again
- it comes from a session **bound to one of the author's devices** (`device_required`)
- it is no more than `MaximumEncryptedMessageBytes` (64 KiB) of ciphertext
- the author has `SendMessages`, as for any post

An encrypted `ChannelMessage` has no `Content`. Instead it carries `Ciphertext`, `Epoch` and
`SenderDeviceId`, and those three are null on a plaintext message.

- **Files.** `send-encrypted` takes an optional `AttachmentIds`: finished uploads of the caller's for
  this channel, claimed for the message before it is stored (see [Attachments](attachments.md)). The
  message then carries `Attachments` — `{attachmentId, kind, extension, ciphertextSize,
  ciphertextSha256}` each — in history and in `message.created`; null for a message without files and
  for a deleted one. The files' names, types and keys are inside the ciphertext. Plaintext `send`
  cannot carry files.

- **Plaintext posting is off by default** (`channels.allowPlaintextMessages`, see
  [Configuration](configuration.md#channels)). The plain `send` answers `400 encryption_required`
  unless an owner turns it back on for clients that cannot encrypt.
- **Messages from before the switch stay plaintext.** Clients mark them as not end-to-end encrypted.
  The owner console's `purge-plaintext` (it asks for `yes`) deletes every one of them and the whole
  deleted-message archive: everything the server could read.
- **Storage.** Encrypted messages live in `raindrop_encrypted_messages`, a table of their own, so
  existing databases gain it without an `ALTER`. `RelationalTextMessageStore` routes each record by
  `TextMessageRecord.IsEncrypted` and merges both tables when reading history. Both are ordered by
  the same `(sent_at, message_id)` cursor, so paging stays exact across old plaintext and new
  ciphertext.
- **Deletion** works the same, as a tombstone: the ciphertext is nulled, `deleted_at`/`deleted_by`
  are set, and the row stays.
- **The archive.** Nothing is archived for an encrypted message: the server never had its text, and
  `ArchivingMessageDeletionListener` skips a message with no `Content`.
- **Forward-only history.** A device can decrypt only what was sent after it joined the channel's
  group, and keeps the plaintext in its own encrypted store. Nothing, the server included, can give a
  new device the keys to older messages. Another of the person's own devices can hand it the plaintext it
  holds, directly, without the server ([Device sync](../../RaindropClient/docs/device-sync.md)).

### Reporting an encrypted message

The server cannot read an encrypted message, so a report has to bring the text with it, in a way that
proves who wrote it. `MessageReportService` does this.

- **The attestation.** When a device sends a message, it signs an *attestation* with its Ed25519
  device key and puts it inside the encrypted payload (`a`). The signature covers
  `"raindrop/message-attestation/v1\n"` followed by the channel id (lower case), the client message
  id, the client's send time in ms, the type and the body. Each text field is a 4-byte big-endian
  length and its UTF-8.
- **Reporting.** A member who reports the message (`ReportMessage`) reveals those fields and the
  attestation. The server recomputes the bytes and verifies the signature against the key of the
  device the stored message came from (`SenderDeviceId`, in `raindrop_devices`; a revoked device
  still counts, since it held that key when it wrote). A reporter can therefore reveal a message, but
  cannot invent one or change its words (`invalid_attestation`). The text may be as long as an encrypted
  message (`MaximumEncryptedMessageBytes`, counted in UTF-8 bytes), not `MaximumMessageLength`. A NUL
  character is stored as U+FFFD, since PostgreSQL cannot store it; the attestation is checked against the
  text as sent.
- **A second key for the device.** An account can certify two keys for one device id and join a group with
  the one the server does not know. If the registered key does not verify the attestation, the server takes
  the key in the report's `sender_certificate` (the certificate the encryption proved), but only when it
  parses, its signature verifies, it names the message's (or edit's) author and sending device, and it is
  under the same identity key as the certificate registered for that device. Otherwise the report is
  `invalid_attestation`.
- **Readers check it too.** Clients hide a text, files or edit payload that could not be reported, so a
  modified app cannot post messages nobody can report
  ([RaindropClient](../../RaindropClient/docs/messages-chat.md#end-to-end-encryption)). A new way of
  attesting therefore needs a new payload type.
- **Where reports go.** Accepted reports are stored in `raindrop_message_reports`, the only place the
  server holds encrypted-message text, and only what a member chose to reveal. They are sent as
  `message.reported` to members with `administrator`, whatever channel the message was in, who can list
  them with `ListReports`, close them with `ResolveReport` and follow the result in `message.report_updated`. The owner console's `reports` command shows the latest 20, and
  the [owner dashboard](dashboard.md#reported-messages) has a page for them.
- **Reviewing reports** (capability `moderation.reports.v1`, always advertised). A report has a
  `status`: open, resolved or dismissed (stored as the names `open`, `resolved`, `dismissed`; a
  report from before the capability is open). `ResolveReport` sets it: resolved or dismissed record who
  closed it (`resolved_by`, absent when the owner did it at the console), when (`resolved_at`) and an optional
  note of at most 500 characters (`invalid_reason` beyond that); open reopens it and clears all three.
  Setting the status a report already has changes nothing and sends no event. It needs `administrator`
  (the owner role included), checked server-wide whatever channel the message was in, and before anything else.
  `manage_messages` alone does not open reports: revealed text is for administrators only.
  `ListReports` with no `channel_id` lists every channel's reports, direct channels' included; with one the
  caller must also see that channel, so somebody else's direct channel is `channel_not_found`. It takes `statuses` (empty: all), and pages newest reported first with `before`,
  `limit` and `next_cursor` (a `MessageCursor` over reported time and report id): 50 by default, at most
  200 (the channel history page sizes), and cut short to fit 384 KiB like a message page.
  Report times are cut to the microsecond so the cursor is exact.
- **What it proves** is authorship: that device wrote those words in that channel. It does not bind
  them to the exact stored ciphertext, which only group members can decrypt. A reporter could present
  a different message the same device genuinely sent in the same channel. File names, mentions and the reply
  target are not covered.
- **Messages with files** are attested under `"raindrop/message-attestation/v2\n"`: the v1 fields,
  then a 4-byte big-endian count of files and, for each in the message's order, its id (lower case, as
  a length-prefixed field) and the 32 bytes of its ciphertext's SHA-256. The report carries them in
  `attested_files`, ids exactly as the payload has them, because that text is what was signed.
- **Which files go with the words.** The report has the message's files when the attestation names at least one
  of them, or when the words are an edit's. Otherwise it is accepted without files, since the attestation may be
  a genuine one of another message, whose words must not be shown with these files. Names that match nothing
  (another id, no id at all) and hashes that differ are ignored, so naming a bogus file cannot block a report.
- **Opening the files** (capability `moderation.report_files.v1`, always advertised,
  `ServerIdentity.ReportFilesCapability`). The reporter can reveal the 32-byte keys of the message's files and
  thumbnails in `revealed_files`, with an edit's report too. A key of another length is `invalid_attachment`;
  an id the message does not carry is ignored, so an author who names a bogus file cannot block reports. A
  message with files and no caption is reported with an empty `body`. The keys need no attestation: a wrong one
  fails to open the file.
- **What the report keeps.** `raindrop_report_files` holds a row for each file the server stored with the
  message (`MessageReport.files`): id, kind, extension, ciphertext size and hash, copied from the server's own
  records, and the key if one was sent. There is no file name, because nothing proves one.
- **Reading one.** `Download` with `report_id` needs `administrator` (`missing_permission` otherwise) and not
  sight of the channel, so it works for direct messages, deleted messages and deleted channels
  (`MessageReportService.RequireFileAsync`, then `AttachmentService.OpenForReportAsync`). A file that is not in
  that report, or has no key, is `attachment_not_found`.
- **How long.** While a report holds a file's key, the attachment maintenance pass keeps the file, even after
  its message or channel is deleted or it has disappeared. `ReportFileKeySweeper`, an hourly hosted service,
  erases the keys of reports closed more than 7 days ago (`MessageReportService.FileRetention`), counted from
  the last time the report was closed or its note changed; reopening before then keeps them. The next maintenance pass removes the file if its message is gone.
- **What this exposes.** The server never decrypts a file. Until the key is erased, though, whoever runs the
  server could technically decrypt a reported file, as they can already read reported text.

## Edits, reactions and replies

**An edit or a reaction is a message update, not a message.** It is encrypted like a message: an MLS
application message in the channel's group, whose `MessagePayload` has type `edit` or `reaction`. But it is
stored apart, in `raindrop_message_updates`, tied to the message it changes. That is why updates are not
sent as ordinary messages: an accepted message pushes, marks the channel unread and takes a slot in
history, and an edit or a reaction must do none of those. An update takes no history slot, sends no push,
leaves no unread dot and moves no read marker.

The server cannot tell an edit from a reaction, or read either. It learns who updated which message, and
when. Everything else is inside the ciphertext.

- **Sending.** `SendMessageUpdate(message_id, update)` needs `SendMessages`, a session bound to a device and
  the capability `messages.updates.v1`. `MessageUpdateService` runs the same ciphertext checks as a message
  (`EncryptedMessageGate`: an MLS application message for this channel's group, a current epoch, the size
  cap), then stores the update and sends `message_updated` to everyone who can see the channel. Updates to a
  message apply in the order the server accepted them (`sent_at`).
- **Limits.** A member can make 30 updates to one message, and members other than the author 100 between
  them. The author is counted apart so that others cannot use up the room an edit needs. The author's updates to a
  message may hold 256 KiB of ciphertext, and everybody else's another 256 KiB. Past a limit the answer is `too_many_updates`. `SendMessageUpdate` and `DeleteMessageUpdate` share the `messages`
  rate-limit class.
- **Taking one back.** `DeleteMessageUpdate(update_id)`: your own always, anyone else's with
  `ManageMessages`. Nothing of it is kept; `changed` is false when it was already gone. Others get
  `message_update_removed`.
- **Reading them.** History carries each message's updates in `ChannelMessage.updates`, oldest first (and
  none for a deleted message); events carry it empty. A device that was away reads the channel's updates
  with `ListMessageUpdates`, newest page first, by the same kind of cursor as history. Each update uses up
  one of its sender's MLS message keys, so the device has to decrypt them in order with the messages it
  missed, not afterwards.
- **Deletion.** Deleting a message, or its channel, removes its updates (`MessageUpdateDeletionListener`),
  and so does `purge-plaintext`. Unlike a message, an update leaves no tombstone.
- **Reporting an edit.** `ReportMessage` takes an `update_id`. The attestation is then the edit's, checked
  against the device that sent the edit (or the certificate presented for it). An update that is not an edit of that message by its author is
  `update_not_found`.
- **What clients check.** The server cannot tell whether an update is honest, so a client honours an edit
  only if the encryption proves its sender is the message's author and the encrypted `target_message_id` is
  the message the update is attached to (so the server cannot move an edit to another message), and the edit
  is properly attested. A reaction
  must be exactly one grapheme.

**A reply** is an ordinary text or files message whose encrypted payload carries `target_message_id`. The
server knows nothing of it, and an older app shows it as a normal message.

**A mention** is the same: the encrypted payload lists `mentions` (a user id and where in the body). The
server is deliberately never told who is mentioned, so a push, which it writes, cannot say "mentioned you",
and a muted channel stays quiet. There is no `@everyone`, because the server could not enforce who may use
it. See [RaindropClient's messages doc](../../RaindropClient/docs/messages-chat.md#mentions).

## Typing

`NotifyTyping(channel_id)` says that the caller is writing. It needs `SendMessages` in a text channel and
the capability `typing.v1`, and `TypingService` sends a `typing` event (`TypingEvent`: channel and user id)
to everybody else who can see the channel. Nothing is stored and nothing says they stopped: clients take it
as true for a few seconds each time. It is a unary call, not a frame on the event stream, because client
actions stay unary and an older server ends a stream that sends it a frame it does not know. At most one
call per member per second is passed on; closer ones are ignored, not refused.

## Pinned messages

A moderator can pin a message to its channel, so that everyone can find it again. `PinMessage(message_id)`
and `UnpinMessage(message_id)` need `ManageMessages` in the channel and the capability `messages.pins.v1`
(always advertised). `ListPins(channel_id)` needs only that the caller can see the channel, and returns the
pins most recently pinned first, each with its message as history gives it.

- **The server sees which message is pinned, never what it says.** A pin is a row in `raindrop_message_pins`
  (message, channel, who pinned it, when). The message stays as encrypted as before, so a client decrypts the
  pinned messages itself.
- **At most 50 pins per channel.** The 51st is refused with `too_many_pins`. Pinning a message that is
  already pinned changes nothing and returns the pin it has; unpinning one that is not pinned is not an
  error (`changed` is false).
- **Deletion.** Deleting a message unpins it, and deleting its channel removes the channel's pins
  (`MessagePinDeletionListener`). `ServerCli purge-plaintext` removes pins along with the messages it deletes.
- **Events.** Every change sends `pins.updated` with all of the channel's pins, to everyone who can see it.
  `PinMessage` and `UnpinMessage` share the `messages` rate-limit class.

## Disappearing messages

A text or direct channel can make its messages go a while after they are sent. `SetDisappearingMessages(channel_id,
seconds)` takes 86400 (a day), 604800 (a week) or 2419200 (four weeks), and 0 to turn it off; anything else is
`invalid_disappearing_time`. It needs `ManageMessages` in the channel, or, in a direct channel, being one of its two
members. The capability is `messages.disappearing.v1` (`DisappearingMessagesCapability`, always advertised).
`DisappearingMessageService` does the work, and the call uses the `changes` rate-limit class.

- **Only messages sent afterwards.** The timer is the channel's `disappear_after_seconds`
  (`ChannelSummary.DisappearAfterSeconds`). `TextChannelService.SendEncryptedAsync` stamps each new message with its
  own `expires_at` (`TextMessageRecord.ExpiresAtUtc`, `ChannelMessage.ExpiresAtUtc`), so changing or clearing the
  timer never touches messages already sent. An edit or reaction copies the expiry of its message
  (`MessageUpdateRecord.ExpiresAtUtc`).
- **Encrypted only.** Deleted plaintext is [archived](#the-deleted-message-archive) for the owner, so while a timer
  is on `SendMessage` is refused with `encryption_required`, whatever `allowPlaintextMessages` says.
- **The sweep.** `DisappearingMessageSweeper`, a hosted service, runs every 30 seconds and takes up to 200 expired
  messages at a time (`ITextMessageStore.FindExpiredAsync`). For each it runs every
  [`IMessageDeletionListener`](#imessagedeletionlistener--the-seam): the updates, files and pin go (a pin sends
  `pins.updated`), and the archive skips encrypted messages. Then `RemoveAsync` deletes the rows for good, tombstones
  included, with no tombstone left in their place.
- **No event.** Nothing tells clients a message went. Each client reads `expires_at` and erases its own copy by its
  own clock. Setting the timer sends `channel.updated` to everyone who can see the channel.
- **Reports are kept.** A report about a message stays in `raindrop_message_reports` after the message goes: the
  reporter revealed the text to the administrators on purpose. Files whose keys they revealed stay too, see
  [Reporting](#reporting-an-encrypted-message).
- **Not a promise.** A member can still copy or screenshot a message, or keep a client that never erases it.
- **Storage.** Migration 0009 adds `expires_at` (indexed on `raindrop_encrypted_messages`) and the channel's
  `disappear_after_seconds`; see [Database modules](database-modules.md#schema-migrations).

## Deletion is a tombstone

**Deleting a message keeps the row.** The text is nulled and `deleted_at`/`deleted_by` are set, so the
message stays in place, rendered by the client as "message deleted." This mirrors how an erased user
account works (see [Users](users.md)): the tie between a message and a UUID is never something anyone
can remove. Keeping the row also keeps history paging honest — the row a client's cursor points at can
never vanish out from under it mid-page.

Deleting a **channel**, by contrast, does remove its messages — the owning `IChannelModule` does that
just before the channel row itself is deleted (see [Channels](channels.md#ichannelmodule)).

### Who may delete what

Two independent rules:

- **Anyone may always delete their own message.** No permission is involved — not `ManageMessages`,
  not `SendMessages` — so a member whose roles grant almost nothing can still take back what they said.
  (They must still be able to *see* the channel: one they cannot see answers `channel_not_found`.)
- Deleting **someone else's** message needs `ManageMessages` (see [Channels](channels.md#permissions)). Having
  created the channel counts for nothing.

The owner's [dashboard](dashboard.md#reported-messages) deletes a reported message through
`TextChannelService.DeleteFromConsoleAsync(messageId)`, with no permission check. It runs the same listeners and sends the same `message.deleted` event, but
`MessageDeletion.DeletedBy` is `Guid.Empty` and the stored and sent `deleted_by` is null. It refuses a direct
channel's message (`missing_permission`).

## The deleted-message archive

Nulling the text destroys it, so before it goes, the original is **copied into the database** —
`raindrop_deleted_messages` — with who wrote it, who deleted it, when, and why. This happens for a single
deleted message *and* for every message in a channel that is deleted (`reason` is `message_deleted` or
`channel_deleted`; it is an open string, so a plugin may add its own).

What the archive is, and is not:

- **It is for the server owner, in the database, and nowhere else.** No call reads it, no
  permission grants it, no event carries it and no client is ever sent it. A deleted message stays
  invisible in every client, exactly as before; the owner reads the table directly.
- **It is not erasure.** Deleting a message hides it from everybody but the owner. It also outlives its
  author's account — an [erased user](users.md) leaves their archived messages behind, tied to the same
  UUID the live ones are — and there is no retention sweeper on it (yet). Clients are expected to say so
  when they ask somebody to confirm a delete.
- **A delete fails rather than lose the copy.** The copy is written first, and if that fails the delete
  is refused with nothing changed and nothing published. A failure part-way can leave a preserved copy of a
  message that is still there, never a deleted message with no copy — and retrying the delete does not
  duplicate it (the message id is the table's key, and the insert skips what is already there).
- **Only text that still exists is copied.** Messages that were deleted before this existed lost their
  text and cannot be recovered; and when a channel is deleted its already-deleted messages are skipped,
  their text having been preserved (or lost) when they were deleted.

### `IMessageDeletionListener` — the seam

The copy is made by the default listener, `ArchivingMessageDeletionListener`, behind a public interface
([`IMessageDeletionListener`](../RaindropServer/Channels/Text/IMessageDeletionListener.cs)) that a plugin can
add another implementation of — to forward deleted messages elsewhere, alert a moderator, and so on.
Register it with `TryAddEnumerable`, so it runs *beside* the default rather than replacing it:

```csharp
public interface IMessageDeletionListener
{
    Task OnMessageDeletingAsync(MessageDeletion deletion, CancellationToken ct);          // one message, content still intact
    Task OnChannelMessagesDeletingAsync(ChannelDeletion deletion, CancellationToken ct); // a whole channel, before its messages go
}
```

Both have a do-nothing default, so a listener implements only what it wants. They run **before** the
text is destroyed, and — unlike [`IRegistrationListener`](users.md) — a listener that throws **stops the
deletion**. That is deliberate (see above), and it means listeners must be idempotent: a failed delete is
retried from the start. The channel hook is called by `TextChannelModule`, not by the shared
`ChannelService`, so the shared channel code still never learns what a message is.

The default archive itself sits behind [`IDeletedMessageStore`](../RaindropServer/Channels/Text/IDeletedMessageStore.cs),
one implementation per database module like every other store.

## History paging

History is paged **backwards, newest page first**, through an opaque cursor
([`MessageCursor.cs`](../RaindropServer/Channels/Text/MessageCursor.cs)). The cursor is a
`(sent_at, message_id)` pair rather than a bare timestamp, because two messages can share a timestamp
and the id is what breaks the tie — so a page boundary always falls between two specific rows, and
paging can neither repeat nor skip a message.

**A page is also cut by size.** gRPC refuses a response over 1 MiB, so a page stops once its ciphertext
reaches a 384 KiB budget (`MessagePage`), even when fewer than `limit` messages fit. `next_cursor` then
points just past the last one returned. A client therefore follows cursors rather than counting messages.
The same budget applies to `ListMessageUpdates`.

Each page itself arrives in **chronological order** (the order it should be rendered in);
`next_cursor` leads further into the past, and is absent at the beginning of the channel.

**Message times are cut to the microsecond** when the message is accepted, the finest a time survives
in every supported database (PostgreSQL keeps no more). So a message's `sent_at` reads back from SQLite,
PostgreSQL and SQL Server exactly as its `message.created` event sent it. Cursors and
[read markers](notifications.md) are compared against both, and would disagree otherwise.

### Reading around a message, and forwards

A client that opens a message older than the newest page (a notification, say) needs the messages
around it, and then a way back to the present. Two more request fields, advertised by the capability
`history.around.v1`, do that:

- `around_message_id` returns a page centred on that message, the message included: about half the page
  before it and half after. It answers `message_not_found` for a message that is not in this channel.
- `after` is a cursor, and returns the page of messages after it. The page before the cursor's message
  always exists, so `next_cursor` is always present then.

A page read either way still arrives in chronological order, and carries `next_cursor` for the past
and, new, `newer_cursor` for the present, which is the last message's cursor and is absent once the
newest message is in the page. Pass `newer_cursor` back as `after` until it is absent. The three ways
to read (`before`, `around_message_id`, `after`) are exclusive: asking for two at once is
`invalid_payload`. The reading is `TextChannelService.ReadAroundAsync`, over
`ITextMessageStore.ReadHistoryAfterAsync`.

## Message API

All authenticated. `raindrop.v1.TextChannelService`:

| RPC | Purpose |
|---|---|
| `SendEncryptedMessage` | Post an end-to-end encrypted message (`channel_id`, `message`, `attachment_ids`) — needs `SendMessages` and a bound session, and `AttachFiles` to carry files |
| `SendMessage` | Post a plaintext message — refused with `encryption_required` unless `allowPlaintextMessages` |
| `GetHistory` | One page of history, newest page first; follow `next_cursor`. `around_message_id` or `after` read around a message or forwards instead |
| `DeleteMessage` | Delete a message: your own always, anyone else's with `ManageMessages` |
| `SendMessageUpdate` | Edit a message or react to it (`message_id`, `update`), encrypted — needs `SendMessages`, a bound session and `messages.updates.v1` |
| `DeleteMessageUpdate` | Take an update back: your own always, anyone else's with `ManageMessages`; `changed` |
| `ListMessageUpdates` | A channel's updates by time, newest page first, for a device that was away |
| `NotifyTyping` | Say you are writing in the channel (`channel_id`) — needs `SendMessages` and `typing.v1`; nothing stored, see [Typing](#typing) |
| `PinMessage` | Pin a message to its channel (`message_id`) — needs `ManageMessages` and `messages.pins.v1`; at most 50 per channel, see [Pinned messages](#pinned-messages) |
| `UnpinMessage` | Unpin it; `changed` says whether it was pinned — needs `ManageMessages` |
| `ListPins` | A channel's pins, most recently pinned first, each with its message |
| `ReportMessage` | Report an encrypted message: `message_id`, `body`, `client_message_id`, `client_sent_at_unix_ms`, `type`, `attestation`, `sender_certificate` (optional), `reason`, `attested_files` for a message with files — its presence, even empty, is what makes the attestation a v2 one — `update_id` when the text is an edit's, and `revealed_files` (the files' keys, `moderation.report_files.v1`) |
| `ListReports` | Reports, newest reported first and paged: `channel_id` (empty: every channel's, direct channels' included — needs `Administrator` server-wide; with one, `Administrator` and sight of the channel), `statuses`, `before`, `limit` — see [Reporting](#reporting-an-encrypted-message) |
| `ResolveReport` | Close a report as resolved or dismissed with an optional note, or reopen it: `report_id`, `status`, `note`; returns the `report` — capability `moderation.reports.v1`, class `changes` |

### Domain contracts

Defined in
[`RaindropServer/Channels/Text/TextChannelContracts.cs`](../RaindropServer/Channels/Text/TextChannelContracts.cs):

- `ChannelMessage(MessageId, ChannelId, AuthorId, Content?, SentAtUtc, Deleted, DeletedAtUtc?, DeletedBy?,
  Ciphertext?, Epoch?, SenderDeviceId?, Attachments?)` — `Content` is null once deleted, and always for
  an encrypted message, which carries `Ciphertext` (null once deleted), `Epoch` and `SenderDeviceId`;
  `Deleted` is the flag a client renders the tombstone from. `Attachments` is a list of
  `MessageAttachment(AttachmentId, Kind, Extension, CiphertextSize, CiphertextSha256?)`.
- `SendEncryptedMessageRequest(ChannelId, Message, AttachmentIds?)` — `Message` is the MLS ciphertext;
  `AttachmentIds` the finished uploads it carries (see [Attachments](attachments.md)).
- `SendMessageRequest(ChannelId, Content)`
- `MessageHistoryRequest(ChannelId, Before?, Limit?, AroundMessageId?, After?)` — `Before` is the
  previous page's `NextCursor`, or omitted for the newest messages; `After` is a `NewerCursor`; `Limit` defaults to the server's configured page size and is
  capped at its configured maximum (see [Configuration](configuration.md#channels)).
- `DeleteMessageRequest(MessageId)`
- `MessageHistoryResponse(ChannelId, Messages, NextCursor?, NewerCursor?)`

### Error codes

On top of the [channel error codes](channels.md#error-codes): `invalid_message`,
`message_too_long`, `message_not_found`, `invalid_cursor`, and for encryption `encryption_required`,
`device_required`, `invalid_mls_message`, `wrong_group`, `group_not_found`, `stale_epoch`, and for
reports `not_encrypted`, `invalid_attestation`, `invalid_reason`, `invalid_attachment` (a revealed key of the wrong length), `report_not_found`, `invalid_report_status`, and for updates `too_many_updates` and
`update_not_found`, and for pins `too_many_pins`, and for disappearing messages `invalid_disappearing_time`. A message carrying files can also
be refused with the [attachment error codes](attachments.md#attachment-api) (`attachments_disabled`,
`too_many_attachments`, `attachment_not_found`, `attachment_already_sent`, `upload_incomplete`,
`invalid_attachment`).

## Related

- [Channels](channels.md) — the container messages live in, and where `IChannelModule` deletes them.
- [Database modules](database-modules.md) — the `raindrop_deleted_messages` table.
- [Notifications](notifications.md) — unread state, which compares read markers with these message positions.
- [Events](events.md) — `message.created`, `message.deleted` (the tombstone), `message.updated` and
  `message.update_removed` are pushed to every
  member who can see the channel, so a connected client need not poll history.
- The client's [messages & chat doc](../../RaindropClient/docs/messages-chat.md) — following the event
  stream, optimistic send and its echo, and how tombstones are rendered.
