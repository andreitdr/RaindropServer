# Attachments

Members can add files of any type to text-channel messages. This page covers how the server takes, stores,
serves and removes them, and which of the owner's rules it can enforce.

- Domain: `RaindropServer/Attachments/`.
- Records: `Data/Relational/RelationalAttachmentStore.cs`.
- Wire surface: `raindrop.v1.AttachmentService`
  ([`attachments.proto`](../../RaindropProto/raindrop/v1/attachments.proto)), served by
  [`AttachmentGrpcService`](../RaindropServer.Grpc/Services/AttachmentGrpcService.cs).

## Contents

- [How it works](#how-it-works)
- [What the server can enforce](#what-the-server-can-enforce)
  - [File size](#file-size)
  - [File type](#file-type)
  - [Previews](#previews)
- [Lifecycle](#lifecycle)
  - [Uploading](#uploading)
  - [Sending](#sending)
  - [Downloading](#downloading)
  - [Deletion and cleanup](#deletion-and-cleanup)
- [Reports](#reports)
- [Storage](#storage)
- [Attachment API](#attachment-api)
  - [Error codes](#error-codes)
- [Configuration](#configuration)
- [Seams for plugins](#seams-for-plugins)
- [Tests](#tests)
- [Related](#related)

## How it works

Files are end-to-end encrypted, like the messages that carry them.

1. The sender's client encrypts each file with a fresh random key in the `raindrop/attachment/v1` format,
   which the Rust core defines
   ([RaindropCrypto's attachments doc](../../RaindropCrypto/docs/attachments.md)).
2. It uploads the ciphertext in a stream of frames.
3. It posts an ordinary encrypted message (`SendEncryptedMessage`). The MLS payload holds the caption and,
   for each file, its id, key, name, MIME type, size and ciphertext hash. The request also lists the
   attachment ids **in cleartext**, so the server can tie the stored blobs to the message for access
   control and deletion.
4. Recipients download the ciphertext and decrypt it on their device.

The server never sees a file's name, MIME type or contents. It learns which channel the file is for, its
declared extension and its size, and the owner's rules are enforced on exactly those.

## What the server can enforce

| Rule (`raindrop.json`) | Enforced on | How far to trust it |
|---|---|---|
| `maximumFileSizeMegabytes`, `maximumFileSizeMegabytesByExtension` | The declared ciphertext length | Exact. See [File size](#file-size) |
| `allowedExtensions`, `blockedExtensions`, `allowFilesWithoutExtension` | The extension the upload declares | A modified client could lie. See [File type](#file-type) |
| `maximumFilesPerMessage`, `maximumPendingUploadsPerMember`, `pendingUploadExpiryHours` | The server's own records | Exact |
| `preview.*` | Nothing; served to clients through `GetAttachmentPolicy` | A hint for clients. See [Previews](#previews) |

### File size

The declared ciphertext length fixes the plaintext length exactly (`AttachmentFormat`):
`ciphertext = 20 + plaintext + 16 × max(1, ⌈plaintext / 65536⌉)`. An impossible length is refused, and the
bytes that arrive can never exceed the declared length. The limit therefore holds without trusting the
client.

### File type

The server cannot check a file's real type, since it never sees plaintext. The clients do two checks:

- The receiving client compares the declared extension with the file name inside the encrypted message,
  and refuses to preview a file whose two disagree.
- Both clients check the file's first bytes (its signature) against its extension, so a `.mp4` that is
  really a program is neither sent nor played.

A blocklist is a courtesy and not a defence, because any file can be renamed. That is also why clients
never open a received file by themselves.

### Previews

Clients render previews themselves. The server cannot make a thumbnail of a file it cannot read, so the
**sender** uploads one as its own `thumbnail` attachment. Thumbnails skip the type rules, because they are
whatever image format the client chose, and are capped at 512 KB.

## Lifecycle

```text
CreateUpload ──► uploading ──Upload stream(s)──► CompleteUpload ──► uploaded ──SendEncryptedMessage──► attached
                      │                                               │                               │
                      └──────── CancelUpload, or pendingUploadExpiryHours ──► deleted ◄── message or channel deleted
                                                                                    │
                                        AttachmentMaintenanceService removes the file (not while a report holds its key)
```

### Uploading

**Create** (`CreateUpload`) resolves the channel (`channel_not_found` when hidden, as for messages),
requires `send_messages` **and** `attach_files` there and a **bound session** (`device_required`), checks
the declared extension and size against every `IAttachmentPolicy`, and reserves an id. It answers with an
`UploadStatus`.

**Upload** (the client-streaming `Upload`) starts with an `UploadHeader {attachment_id, offset}`. Data
frames follow, each of at most `upload_frame_bytes` (256 KiB, `AttachmentGrpcService.FrameBytes`); a bigger
one is `chunk_too_large`. The offset must be exactly what the server has received
(`upload_offset_mismatch` otherwise), and nothing may run past the declared size (`chunk_too_large`).

The service writes the frames as a run of **chunks** of at most 8 MiB
(`AttachmentOptions.UploadChunkBytes`) through `AttachmentService.WriteChunkAsync`. Each chunk is committed
as it completes, so the database is touched once per chunk and not once per frame. Writes to one upload are
serialised in-process.

**Resume** (`GetUploadStatus`) gives `received_size`, the end of the last committed chunk, and the next
`Upload` starts there. A stream that breaks keeps every committed chunk but loses the one in flight, so up to
one chunk (8 MiB) is sent again. Storage truncates to the committed offset first.

**Complete** (`CompleteUpload`) needs every byte to be there (`upload_incomplete`) and to hash to the
SHA-256 the uploader computed. A mismatch throws the upload away (`hash_mismatch`). The file is then
committed in storage and becomes `uploaded`. Completing twice is not an error.

### Sending

`SendEncryptedMessage` names the files in `attachment_ids`. Every file must be the caller's, finished,
uploaded for this channel and not already sent. A message carries at most `maximumFilesPerMessage` files,
plus at most one thumbnail per file. `attach_files` is checked again here, since it may have been taken
away since the upload. Plaintext `SendMessage` cannot carry files.

The files are claimed for the new message **before** it is stored, all or none: a conditional
`UPDATE … WHERE state = 'uploaded'` per file, in one transaction. Two messages can therefore never carry
one file. If storing the message fails, the files are released again.

### Downloading

`ChannelMessage.attachments` lists `MessageAttachment {attachment_id, kind, extension, ciphertext_size,
ciphertext_sha256}` in history and in `message_created`.

The server-streaming `Download` sends the ciphertext to anybody who can see the channel. Before a file is
sent in a message, only its uploader can download it. The stream is a `DownloadHeader {ciphertext_size,
offset}` and then data frames from the requested `offset`. A client resumes by asking for the size of what
it already has and appending; an offset past the end is `invalid_offset`. A file whose record exists but whose
bytes storage has lost is `attachment_unavailable`.

Everything else (an unknown id, a hidden channel, somebody else's unsent upload) is the same
`attachment_not_found`, so ids cannot be probed. With `report_id`, an administrator reads a
[reported file](#reports).

Turning `attachments.enabled` off refuses new uploads and new messages with files
(`attachments_disabled`). Files already sent can still be downloaded.

### Deletion and cleanup

`AttachmentDeletionListener`, an
[`IMessageDeletionListener`](messages.md#the-imessagedeletionlistener-seam), marks the files of a deleted
message or channel `deleted`. That is quick and idempotent, as that interface requires. Attachments are
**not** copied into the [deleted-message archive](messages.md#the-deleted-message-archive): they are
ciphertext whose key went with the message.

`AttachmentMaintenanceService` runs at startup and every `MaintenanceInterval` (10 minutes):

- It expires uploads older than `pendingUploadExpiryHours` that were never sent.
- It removes the files and rows of `deleted` records, except those whose key a report still holds
  (`ListDeletedAsync` skips them).
- At startup and daily, it removes stored files that no record points at, left by a crash between writing
  and recording, once they are older than the upload expiry.

## Reports

A message that carries files is attested under `raindrop/message-attestation/v2`, which signs each file's
id and ciphertext hash as well as the text. `ReportMessage` sends them in `attested_files`, and the server
verifies the v2 signature. The report shows the message's files only when the attestation names at least
one of them, or when the reported text is an edit's, so a reporter cannot pair the author's words with
another message's files. The byte layout and the rules are in
[Messages](messages.md#reporting-an-encrypted-message).

A report can also reveal the files' keys (capability `moderation.report_files.v1`). An administrator then
downloads a file with `Download`'s `report_id` and decrypts it in the app; the server never does. While
the report holds the key, the file is kept. The key is erased 7 days after the report is closed (see
[Reported files](messages.md#reported-files)).

## Storage

`IAttachmentStorage` holds the bytes, all of them ciphertext. The default,
`LocalFolderAttachmentStorage`, keeps them under `attachments.storagePath` (relative to the executable;
`/app/data/attachments` in Docker, on the mounted volume) in two levels of subfolders named after each key
(`ab/cd/abcd…`). An upload in progress is `<key>.part`, and becomes the file by a rename on completion, so
a reader never sees half a file. Keys are 32 hex digits and anything else is refused, so a key cannot lead
out of the folder.

**Back the folder up with the database.** The database says which message each file belongs to, and the
folder holds the file.

`AttachmentStorageStartupCheck` makes sure the folder can be written to before the server listens, and
warns when the disk under it has less room than the largest file the server accepts.

## Attachment API

All calls are authenticated. `raindrop.v1.AttachmentService`:

| RPC | Request → Response |
|---|---|
| `GetAttachmentPolicy` | → `AttachmentPolicy`, below |
| `CreateUpload` | `{channel_id, extension, ciphertext_size, kind}` → `UploadStatus` (`ATTACHMENT_KIND_UNSPECIFIED` means a file) |
| `Upload` *(client stream)* | `UploadHeader {attachment_id, offset}`, then `data` frames → `UploadStatus` |
| `GetUploadStatus` | `{attachment_id}` → `UploadStatus` |
| `CompleteUpload` | `{attachment_id, ciphertext_sha256}` → `UploadStatus` |
| `CancelUpload` | `{attachment_id}` → `{attachment_id}` |
| `Download` *(server stream)* | `{attachment_id, offset, report_id?}` → `DownloadHeader {ciphertext_size, offset}`, then `data` frames |

`AttachmentPolicy` is `{enabled, maximum_file_bytes, maximum_file_bytes_by_extension, allowed_extensions?,
blocked_extensions, allow_files_without_extension, maximum_files_per_message, maximum_thumbnail_bytes,
preview_extensions, preview_auto_load_maximum_bytes, upload_frame_bytes}`. An absent `allowed_extensions`
means any extension that is not blocked.

`UploadStatus` is `{attachment_id, state, ciphertext_size, received_size, frame_bytes, expires_at}`. Its
state is the enum `UploadState` (`UPLOADING`, `UPLOADED`, `ATTACHED`).

Both streams are described in RaindropProto's [streams doc](../../RaindropProto/docs/streams.md).
`GetServerInfo` advertises the capability `attachments.v1` while `attachments.enabled` is on. `CreateUpload`
and `Upload` are in the `uploads` [rate-limit class](configuration.md#ratelimits); a stream counts once,
however many frames it carries.

### Error codes

| When | Codes |
|---|---|
| Permission and access | `attachments_disabled`, `device_required`, `missing_permission`, `channel_not_found`, `attachment_not_found` |
| Starting an upload | `invalid_attachment`, `file_type_not_allowed`, `file_too_large`, `too_many_pending_uploads` |
| Uploading | `upload_offset_mismatch`, `chunk_too_large`, `invalid_frame` (a stream that does not start with its header, or has a second one), `upload_finished` |
| Completing | `upload_incomplete`, `hash_mismatch` |
| Sending or cancelling | `too_many_attachments`, `attachment_already_sent` |
| Downloading | `invalid_offset`, `attachment_unavailable` (the record exists but storage lost the file) |

## Configuration

See [Configuration](configuration.md#attachments). The console's `attachments` command shows how many
files are stored and how much room they take.

## Seams for plugins

`AddRaindropAttachments(configure?)` registers all of these, and `AddRaindropServer` calls it **before**
`AddRaindropChannels`. Everything is `TryAdd`, so a plugin's earlier registration wins.

| Seam | Default | Use |
|---|---|---|
| `IAttachmentStorage` | `LocalFolderAttachmentStorage` | Keep files in object storage, a network share and so on |
| `IAttachmentPolicy` (enumerable) | `ConfiguredAttachmentPolicy`, the `raindrop.json` rules | Add a rule beside it, such as a per-member quota or a channel that takes only images. Every policy must agree |
| `IAttachmentListener` (enumerable) | None | Told when a file is uploaded, sent in a message or removed. A listener that throws is reported and stepped over |
| `IAttachmentStore` | `RelationalAttachmentStore`, via `IDatabaseDriver.CreateAttachmentStore` (a refusing default for older drivers) | Persistence for the records |
| `IMessageAttachments` (in `Channels/Text/`) | `AttachmentService`, or `NoMessageAttachments` when nothing registered one | How text channels hand files to whatever stores them, without depending on it |

Inside the server, kinds (`file`, `thumbnail`) and states are open strings. On the wire they are the enums
`AttachmentKind` and `UploadState`.

## Tests

`RaindropServer.Tests/AttachmentTests.cs` covers:

- the length formula against the Rust core's numbers
- every configuration rule, the megabyte conversion and the size map in `raindrop.json`
- the store on every database: claim races, all-or-nothing claims, ordered chunk progress, deletion and
  expiry
- the service rules end to end over a real folder: permissions, policy refusals, chunk order and size,
  hash mismatch, who may download, deletion and orphan removal
- the v2 attestation bytes against a golden vector that the client checks too

`GrpcTests.cs` covers the streams over a real gRPC client: an upload in frames that straddle chunks,
resumed after an offset mismatch, completed, and downloaded from an offset; an oversized frame; and a
download of an id the caller cannot reach.

`ReportFilesTests.cs` covers reported files: the store on every database, keeping and erasing keys, and who
may open one.

## Related

- [Messages](messages.md), [Configuration](configuration.md) and
  [Roles & permissions](roles-and-permissions.md)
- [RaindropCrypto: attachments](../../RaindropCrypto/docs/attachments.md): the format
- [RaindropClient: attachments](../../RaindropClient/docs/attachments.md): encrypting, uploading, previews
