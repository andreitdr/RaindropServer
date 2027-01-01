# Configuration

The server reads `raindrop.json` at startup, and `RAINDROP_*` environment variables override it. This page lists
every setting, says what is checked before the server listens, and describes the owner's console.

## Contents

- [How settings are read](#how-settings-are-read)
- [`raindrop.json` reference](#raindropjson-reference)
  - [Defaults and the shipped file](#defaults-and-the-shipped-file)
  - [`urls`](#urls), [`tls`](#tls), [`database`](#database), [`users`](#users), [`channels`](#channels),
    [`roles`](#roles), [`voice`](#voice)
  - [`attachments`](#attachments), [`notifications`](#notifications), [`dashboard`](#dashboard),
    [`rateLimits`](#ratelimits)
- [Environment variable overrides](#environment-variable-overrides)
- [Startup validation](#startup-validation)
  - [How it is put together](#how-it-is-put-together)
  - [Going and looking](#going-and-looking)
  - [Checking without starting](#checking-without-starting)
- [The owner console](#the-owner-console)
  - [Commands](#commands)
  - [How grants work](#how-grants-work)
  - [Without a TTY](#without-a-tty)
- [Related](#related)

## How settings are read

`ServerCli/raindrop.json` is copied next to the executable and read by `ServerConfig.Load()`
([`ServerCli/ServerConfig.cs`](../ServerCli/ServerConfig.cs)). The file may contain comments and trailing commas.
Without a file the server warns and runs on its defaults: SQLite, localhost, no voice.

[Environment variables](#environment-variable-overrides) override the file. The Docker container is configured
that way, without editing it.

## `raindrop.json` reference

These are the defaults, for the sections that every server uses. `attachments`, `notifications`, `dashboard` and
`rateLimits` have their own examples further down.

```json
{
  "urls": [ "https://localhost:5001" ],

  "tls": {
    "certificatePath": "raindrop.pfx",
    "certificatePassword": null,
    "hostNames": null,
    "identityKeyPath": "server-identity.key",
    "allowTls12": false
  },

  "database": {
    "provider": "sqlite",
    "connectionString": "Data Source=raindrop.db",
    "autoCreateSchema": true,
    "wipeOnStartup": false
  },

  "users": {
    "dataRetentionDays": 730,
    "sessionIdleTimeoutHours": 12,
    "recoveryWaitDays": 7,
    "registration": "open",
    "maximumKickDays": 30
  },

  "channels": {
    "maximumMessageLength": 4000,
    "defaultHistoryPageSize": 50,
    "maximumHistoryPageSize": 200,
    "allowPlaintextMessages": false,
    "allowDirectMessages": true
  },

  "roles": {
    "defaultMemberPermissions": [ "view_channel", "send_messages", "attach_files", "create_channels", "connect", "speak", "video", "screen_share" ],
    "firstMemberBecomesOwner": true
  },

  "voice": {
    "provider": null,
    "maximumParticipants": 25,
    "maximumCameraPublishers": 6,
    "maximumScreenShares": 2,
    "maximumScreenShareHeight": 1080,
    "maximumScreenShareFrameRate": 60,
    "startupCheck": "warn",
    "livekit": {
      "apiUrl": "http://localhost:7880",
      "apiKey": null,
      "apiSecret": null,
      "allowWeakSecret": false
    }
  }
}
```

### Defaults and the shipped file

The shipped `raindrop.json` differs from the defaults in these places:

- `dashboard.enabled` is `true`.
- `attachments.maximumFileSizeMegabytesByExtension` has the entries shown [below](#attachments). Left out, no
  extension has a limit of its own.

Voice is off, as it is by default: the file holds no LiveKit key or secret.
[Voice](voice.md#the-livekit-key-and-secret) says how to switch it on, and what to do about the secret that
releases up to 26.12.0 Beta 2 shipped.

### `urls`

The addresses to listen on, all `https://`. Relative TLS certificate paths (below) resolve against the
executable's directory; the SQLite database path resolves against the working directory.

### `tls`

See [Transport security](transport-security.md) for self-signed certificates and fingerprint pinning.

- `enabled` must be `true`, which is the default; leave it out. It is still read so an older `raindrop.json`
  loads. `false` is a startup error, because clients pin this server's own certificate and speak gRPC over HTTP/2
  to it, so TLS always ends here. A reverse proxy in front of the server has to pass TLS through rather than
  terminate it.
- `certificatePath` is the certificate file. If nothing exists there on first start, the server generates a
  self-signed certificate (see [`ServerCertificate`](../RaindropServer/Security/ServerCertificate.cs)). Point it
  at a CA-issued PFX to skip client-side pinning entirely.
- `certificatePassword` is the PFX's password, if any.
- `hostNames` is optional and used when generating a self-signed certificate. Left out, the names come from
  `urls`, with this machine's name standing in for a wildcard address. `localhost` is always included.
- `identityKeyPath` is the server's long-lived identity key, generated on first start. It signs the certificate's
  fingerprint, so you can
  [replace the certificate](transport-security.md#the-server-identity-key-changing-the-certificate-without-breaking-pins)
  without clients refusing it. In a container, a path relative to the executable is inside the container's own
  layer and is lost when the container is recreated. The Docker image therefore sets
  `RAINDROP_TLS_IDENTITY_KEY_PATH` to put the key on the volume beside the certificate.
- `allowTls12` also accepts TLS 1.2. It is off by default: TLS 1.3 only, except on macOS, which cannot serve 1.3
  alone (see Transport security).

The identity key must persist across restarts and redeploys, and belongs in backups. Losing it locks out every
client that pinned it. The certificate can be replaced freely as long as the identity key stays.

### `database`

See [Database modules](database-modules.md) for how drivers work.

- `provider` is the name of the driver to enable: `sqlite`, `postgres`, `sqlserver`, or a third-party driver's
  name. Case does not matter.
- `connectionString` has an example per provider in
  [Database modules](database-modules.md#the-three-shipped-drivers).
- `autoCreateSchema`: when `true`, every startup creates missing tables and indexes and applies pending
  [schema migrations](database-modules.md#schema-migrations). When `false`, which is reported as a warning, the
  server only reads the schema status and refuses to start if the database is newer than this build or has pending
  migrations. `ServerCli migrate --script` prints the pending SQL to run by hand.
- `wipeOnStartup` is for development only. When `true`, every table is dropped before the schema is created
  again, so the server starts from an empty database every time. There is no confirmation and no undo, and a
  startup warning says so whenever it is on. `RAINDROP_DEV_WIPE_DATABASE` overrides it; see
  [Local development & Docker](local-development-and-docker.md#wiping-the-database-on-every-start).

### `users`

See [Users](users.md) for the account rules these configure.

- `dataRetentionDays` is how long the username of a `left_preserved` account survives before
  `RetentionCleanupService` erases it. From 1 to 730: `UserOptions.MaximumDataRetention` caps it at two years.
- `sessionIdleTimeoutHours` is how long an idle session stays valid, from one minute to 90 days. More than 30 days
  or less than 15 minutes is a warning.
- `recoveryWaitDays` is how long a device waits before it is let in when it recovered the identity with the
  recovery words but has [no authenticator or backup code](e2ee.md#recovering-without-the-authenticator)
  (`E2eeOptions.RecoveryWait`). The account's devices are told and can cancel. `0` lets nobody in without a code.
  Above 90 is an error, below one day a warning.
- `registration` says who may make a new account: `open` (the default) or `invite`, where a new account needs a
  valid [invite code](members.md#invites) (`invite_required` / `invite_invalid`). Anything else is an error.
  Members who left on their own, and removed members whose removal is over, return without a code.
  `GetServerInfo` sends the setting to clients. `RAINDROP_REGISTRATION` overrides it.
- `maximumKickDays` is the longest a kick may last (default 30; `UserOptions.MaximumKickDuration`), from one hour
  to 365 days. A longer kick is refused as `invalid_removal`.
- `minimumPasswordLength` is obsolete. It is still accepted so an older `raindrop.json` loads, but it only
  produces a startup warning ("no longer does anything"): members sign in with a device key and there are no
  passwords. Remove it.

### `channels`

See [Messages](messages.md) for how history is paged.

- `maximumMessageLength`: a longer message is refused with `message_too_long`. It does not apply to encrypted
  messages, which the server cannot read. At most 1,000,000 characters; above 64,000 is a warning.
- `defaultHistoryPageSize` is used when a history request omits `Limit`. More than `maximumHistoryPageSize` is an
  error.
- `maximumHistoryPageSize`: a larger requested `Limit` is silently trimmed down to it. At most 10,000; above 1,000
  is a warning.
- `allowPlaintextMessages` says whether the plaintext `send` still works. It is off by default, so every message
  must be [end-to-end encrypted](messages.md#end-to-end-encryption). Turn it on only for clients that cannot
  encrypt.
- `allowDirectMessages` says whether members may write to each other in
  [direct channels](channels.md#direct-messages) only the two of them can see. It is on by default. When off, the
  capability `channels.direct.v1` is not advertised, `OpenDirect` is refused with `direct_messages_disabled`, and
  existing direct channels stay readable but closed to posting.

The largest encrypted message is 65536 bytes of ciphertext, and a
[reported](messages.md#reporting-an-encrypted-message) text may be that many bytes of UTF-8. This is
`ChannelOptions.MaximumEncryptedMessageBytes`, which a program hosting the library can change.
`raindrop.json` has no setting for it: writing `maximumEncryptedMessageBytes` there is a startup error.

### `roles`

See [Roles & permissions](roles-and-permissions.md) for the model these configure.

- `defaultMemberPermissions` lists permission names (see
  [the table of them](roles-and-permissions.md#permissions)). They seed the `everyone` role the first time this
  server ever runs and never again, so changing the setting later does not change a server that already has its
  roles. A name this build does not know is a startup error naming the setting; otherwise the role would silently
  grant less than the owner intended. Permissions that administer the server are a warning here, and so is
  leaving out `view_channel`.
- `firstMemberBecomesOwner` says whether the first UUID to register is automatically granted the
  [`owner` role](roles-and-permissions.md#the-two-built-in-roles). Turn it off for a server whose owner should be
  granted the role from the console.
- `channelCreatorModeratesOwnChannels` is obsolete. It is still accepted so an older `raindrop.json` loads, but it
  only produces a startup warning. Roles are the only source of permissions, so creating a channel grants its
  creator nothing. Remove it, and give the members who should rename, delete or moderate channels a role with
  `rename_channels`, `delete_channels` or `manage_messages`.

### `voice`

See [Voice](voice.md) for how calls work.

- `provider` is the media server that carries voice calls: `livekit`, or `null` for none. With none, voice
  channels can be created but joining one is refused with `voice_unavailable`. Any other name is a startup error.
- `maximumParticipants` is the most members one call holds, from 2 to 1000 (`channel_full` beyond it). More than 50
  is a warning.
- `maximumCameraPublishers` is how many members of one call may send their camera at once
  (`camera_limit_reached` beyond it), 0 to 50. It is much smaller than `maximumParticipants` on purpose: every
  camera goes to everybody else in the call, so it costs an order of magnitude more than voice. `0` switches
  camera video off: no member is granted a camera and `voice.video.v1` is not advertised, so clients show no
  camera button. A value above `maximumParticipants` is reported as unreachable, and one above 12 with the number
  of video streams it implies.
- `maximumScreenShares` is how many members of one call may share a screen or a window at once
  (`screen_share_limit_reached` beyond it), 0 to 10, 2 by default. `0` switches screen sharing off: nobody is
  granted a share and `voice.screen.v1` is not advertised. A value above `maximumParticipants` is reported as
  unreachable, and one above 3 with what it costs at the most the next two settings allow.
- `maximumScreenShareHeight` and `maximumScreenShareFrameRate` are the best a shared screen may be sent at: 480,
  720 or 1080 lines (1080 by default) at 15, 24, 30 or 60 frames a second (60 by default). See
  [the best quality of a share](#the-best-quality-of-a-share).
- `startupCheck` is how hard the server looks for the media server before it starts listening. `off` does not
  look, `warn` (the default) reports an unreachable one and starts anyway, and `require` refuses to start without
  it. A media server that answers and refuses these credentials
  [stops the server](voice.md#what-is-checked-at-startup) whichever this is.
- `livekit.apiUrl` is where this server reaches LiveKit's API and signalling; keep it private. Clients never
  connect to it. They go through this server's relay (`/api/channels/voice/signal`), over its pinned TLS. Only
  LiveKit's media ports (UDP 7882, TCP 7881) need to be reachable from outside. The address must be `https://`
  unless it is a loopback address or a single-label (container) host name.
- `livekit.apiKey` and `livekit.apiSecret` are the key pair LiveKit was configured with (`LIVEKIT_API_KEY` and
  `LIVEKIT_API_SECRET` in `.env` for docker-compose). Both are required when the provider is `livekit`. The secret
  must be 32 or more random characters (`openssl rand -base64 48`). Prefer `RAINDROP_LIVEKIT_API_SECRET` to
  writing the secret into this file.
- `livekit.allowWeakSecret` accepts a short or well-known secret such as LiveKit's `--dev` `secret`. It is only
  for a throwaway server on your own machine.

#### The best quality of a share

A height or frame rate other than the ones above is a startup error naming the ones that are taken. A sharer picks
their own maximum up to these settings, or leaves it automatic (1080p at 30). Each watcher is sent a smaller
version when their own connection cannot carry the full one.

Lower either setting to spend less of the media server's bandwidth on shares: at the defaults a share is up to 6
Mbit/s to each watcher, at 720 and 30 up to 2. Clients hold themselves to these settings. The server cannot check,
because a call's media is end-to-end encrypted and never passes through it. [Voice](voice.md#how-good-a-share-may-be)
has the full table.

### `attachments`

See [Attachments](attachments.md) for the model these configure. Files are end-to-end encrypted, so the server
never sees a name or contents. It enforces these rules on what an upload declares in the clear: its extension, and
a ciphertext length that fixes the plaintext length exactly.

```json
"attachments": {
  "enabled": true,
  "storagePath": "attachments",
  "maximumFileSizeMegabytes": 25,
  "maximumFileSizeMegabytesByExtension": { "mp4": 500, "mov": 500, "webm": 500, "zip": 100 },
  "allowedExtensions": null,
  "blockedExtensions": [ "exe", "msi", "bat", "cmd", "com", "scr", "pif", "vbs", "vbe", "jse", "wsf", "hta", "cpl", "ps1", "lnk", "jar", "apk" ],
  "allowFilesWithoutExtension": true,
  "maximumFilesPerMessage": 10,
  "pendingUploadExpiryHours": 24,
  "maximumPendingUploadsPerMember": 20,
  "preview": {
    "extensions": [ "png", "jpg", "jpeg", "gif", "webp", "mp4", "webm", "mov", "mp3", "m4a", "ogg", "wav", "flac", "opus" ],
    "autoLoadMaximumMegabytes": 10
  }
}
```

- `enabled` says whether members may add files at all. When off, the upload calls answer `attachments_disabled`, a
  message naming a file is refused, and `attachments.v1` is not advertised.
- `storagePath` is the folder encrypted files are kept in, relative to the executable (`/app/data/attachments` in
  Docker). Back it up with the database. Startup checks that it is writable; a disk with less room than the
  largest accepted file is a warning.
- `maximumFileSizeMegabytes` is the largest file, in megabytes of plaintext (1 MB = 1,048,576 bytes), between 1 and
  1,048,576. Above 4,096 is a warning.
- `maximumFileSizeMegabytesByExtension` sets larger or smaller limits for particular extensions. A limit for an
  extension that can never be uploaded is an error.
- `allowedExtensions`: `null` accepts any type that is not blocked; a list accepts only those.
- `blockedExtensions` are never accepted, whatever `allowedExtensions` says. Left out, the list above applies, and
  `[]` blocks nothing. An extension in both lists is an error.
- `allowFilesWithoutExtension` says whether a file with no extension may be uploaded. An empty `allowedExtensions`
  with this off accepts nothing and is an error.
- `maximumFilesPerMessage` is 1 to 100 files per message. Each may also carry a thumbnail.
- `pendingUploadExpiryHours`: uploads never sent in a message are thrown away after this (1 hour to 30 days).
- `maximumPendingUploadsPerMember` is how many uploads one member may have waiting, 1 to 1000. Fewer than
  `maximumFilesPerMessage` is an error.
- `preview.extensions` are the types clients show inline (images, video, audio) when they can render them;
  everything else is a file to save. An entry that can never be uploaded is a warning.
- `preview.autoLoadMaximumMegabytes` is the largest previewable file a client loads without being asked. `0` never
  loads one unasked.

Write extensions in lower case without the dot. `".png"` or `"PNG"` is an error that says how to write it, and a
repeated entry is a warning. The size overrides are a map whose keys are yours to choose, but the section around it
is still checked strictly: a misspelled setting beside the map is reported, and so is a value in it that is not a
whole number.

### `notifications`

See [Notifications](notifications.md) for the model this configures.

```json
"notifications": {
  "enabled": false,
  "pushGatewayUrl": null,
  "pushTimeoutSeconds": 10
}
```

- `enabled` says whether this server keeps read markers and mutes, lets clients notify for its messages and pushes
  to phones. It is off by default, because it is [the owner's choice](notifications.md#the-owners-switch). When
  off, the server does not advertise `notifications.v1`, `NotificationService` answers every call with
  `notifications_disabled`, nothing is stored or published, and no push gateway is named in the handshake or used.
  `deploy.sh` [asks the question](deployment.md#the-server-setup-notifications) and sets
  `RAINDROP_NOTIFICATIONS_ENABLED`.
- `pushGatewayUrl` is the [push gateway](push-gateway.md) this server sends phone pushes through, for example
  `https://push.example.org`: your own, on your own domain. Clients are told it in the handshake and register with
  it. It is only used while `enabled` is true; set while that is off, it is a warning and does nothing. Left out
  (`null`) or empty, the server sends no pushes and phones hear about messages only while the app is running, which
  is a warning at startup too. It must be an `https` address (a loopback address may use plain http); anything else
  is an error.
- `pushTimeoutSeconds` is how long one call to the gateway may take before it counts as failed, 1 to 60 seconds.
  The default is 10.

### `dashboard`

The [owner dashboard](dashboard.md) is off unless set. The shipped `raindrop.json`, which the Docker image
includes, turns it on:

```json
"dashboard": {
  "enabled": true,
  "url": "https://0.0.0.0:5002",
  "allowedNetworks": [ "127.0.0.0/8", "::1/128", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "fc00::/7", "fe80::/10" ],
  "credentialsPath": "dashboard-account.json",
  "sessionIdleMinutes": 30
}
```

- `url` is an https address on a port of its own, served with the server's certificate. A port that `urls` already
  uses is an error, because every client can reach whatever listens there.
- `allowedNetworks` lists CIDR blocks. Connections from anywhere else are closed before TLS. Left out, the private
  ranges above apply. An empty list is an error, and so is an entry that is not a network or has bits set past its
  prefix (`192.168.1.5/24`). `0.0.0.0/0` or `::/0` is a warning.
- `credentialsPath` is the file with the dashboard's username and password hash, relative to the executable. Delete
  it (or run `dashboard-reset`) to set the dashboard up again.
- `sessionIdleMinutes` is how long a signed-in browser may sit idle. A sign-in lasts 12 hours at most.

### `rateLimits`

How often one caller may call. Signed-in calls are limited per account: every device and session of it shares the
allowance, and signing in again does not refill it. Anonymous calls are limited per remote address.

```json
"rateLimits": {
  "enabled": true,
  "anonymousRequestsPerMinute": 60,
  "messages": { "burst": 30, "perMinute": 120 },
  "uploads":  { "burst": 20, "perMinute": 60 },
  "changes":  { "burst": 15, "perMinute": 30 },
  "default":  { "burst": 300, "perMinute": 1200 }
}
```

- `enabled`: `false` switches off the per-account limits. The anonymous limit stays on.
- `anonymousRequestsPerMinute` is the per-address limit shared by `BeginAuth`, `CompleteAuth`, `RequestRecovery`,
  `GetSealedRoot`, `GetRecoveryAuthority`, `StartPairing`, `CheckUsername` and `GetUserStatus`, counted per IPv4
  address or per IPv6 /64. `0` means unlimited and is a warning; a negative number is an error.
- `messages`, `uploads`, `changes` and `default` are each a token bucket per account. `burst` is how many calls can
  go at once (at least 1). `perMinute` is the steady refill rate: `0` is unlimited, a negative number is an error,
  and a very low one is a warning. Either may be left out to keep its default.

| Class | Calls |
|---|---|
| `messages` | Sending, deleting and reporting messages; sending and deleting updates to them; pinning and unpinning |
| `uploads` | `CreateUpload` and `Upload`; a stream counts once, so a resume costs one call |
| `changes` | Channel, category and role changes (including `SetDisappearingMessages`), opening a direct channel, blocking and unblocking, `ResolveReport`, `ChangeUsername`, the member-removal and invite calls, and `SetProfile` |
| `default` | Everything else signed in; `EventService.Connect` counts once per stream |

A refusal is `rate_limited` with a `RetryInfo`, and the message says how long to wait. See
[gRPC services](grpc-services.md#rate-limits).

## Environment variable overrides

A variable that is set but empty overrides nothing and is a warning. On/off variables take `true`, `1`, `yes` or
`on`, and `false`, `0`, `no` or `off`.

| Variable | Overrides |
|---|---|
| `RAINDROP_URLS` | `urls`, separated by semicolons |
| `RAINDROP_DB_PROVIDER` | `database.provider` |
| `RAINDROP_DB_CONNECTION_STRING` | `database.connectionString` |
| `RAINDROP_DEV_WIPE_DATABASE` | `database.wipeOnStartup`. Development only: drops every table on startup |
| `RAINDROP_TLS_ENABLED` | `tls.enabled`; only `true` is accepted |
| `RAINDROP_TLS_CERTIFICATE_PATH` | `tls.certificatePath` |
| `RAINDROP_TLS_CERTIFICATE_PASSWORD` | `tls.certificatePassword` |
| `RAINDROP_TLS_IDENTITY_KEY_PATH` | `tls.identityKeyPath`. The Docker image and `docker-compose.yml` point it at `/app/data/server-identity.key`, on the mounted volume |
| `RAINDROP_REGISTRATION` | `users.registration`: `open` or `invite` |
| `RAINDROP_VOICE_PROVIDER` | `voice.provider` |
| `RAINDROP_VOICE_STARTUP_CHECK` | `voice.startupCheck` |
| `RAINDROP_LIVEKIT_API_URL` | `voice.livekit.apiUrl` |
| `RAINDROP_LIVEKIT_API_KEY` | `voice.livekit.apiKey` |
| `RAINDROP_LIVEKIT_API_SECRET` | `voice.livekit.apiSecret` |
| `RAINDROP_LIVEKIT_ALLOW_WEAK_SECRET` | `voice.livekit.allowWeakSecret` |
| `RAINDROP_ATTACHMENTS_ENABLED` | `attachments.enabled` |
| `RAINDROP_ATTACHMENTS_PATH` | `attachments.storagePath` |
| `RAINDROP_ATTACHMENTS_MAX_MB` | `attachments.maximumFileSizeMegabytes` (a whole number) |
| `RAINDROP_NOTIFICATIONS_ENABLED` | `notifications.enabled` |
| `RAINDROP_NOTIFICATIONS_PUSH_GATEWAY_URL` | `notifications.pushGatewayUrl` |
| `RAINDROP_DASHBOARD_ENABLED` | `dashboard.enabled` |
| `RAINDROP_DASHBOARD_URL` | `dashboard.url`. The Docker image sets `https://0.0.0.0:5002` |
| `RAINDROP_DASHBOARD_ALLOWED_NETWORKS` | `dashboard.allowedNetworks`, as a comma-separated list |
| `RAINDROP_DASHBOARD_CREDENTIALS_PATH` | `dashboard.credentialsPath`. The Docker image and `docker-compose.yml` point it at `/app/data/dashboard-account.json`, on the mounted volume |
| `RAINDROP_RATE_LIMITS_ENABLED` | `rateLimits.enabled` |

## Startup validation

Every setting is checked before the server listens, and everything wrong is reported at once, so an owner with
three mistakes does not have to restart three times to find them all. Errors stop the server. Warnings are printed
and it carries on.

```
Checked raindrop.json:
  error   voice.maxParticipants: is not a setting this server has, so it does nothing.
          Did you mean 'maximumParticipants'?
  error   database.provider: is 'sqlite3', which is not an installed database driver.
          Did you mean 'sqlite'? Installed drivers: postgres, sqlite, sqlserver.
  warning channels.allowPlaintextMessages: is on, so members may post messages this server can read
          and store in the clear.
Cannot start Raindrop until the errors above are fixed.
```

A misspelled setting is an error. JSON deserialization ignores a name it does not know, which would leave the
server running on a default nobody chose: `apisecrets` instead of `apiSecret` prints no warning, it just never
reaches LiveKit. A misspelled `RAINDROP_*` variable is only a warning, since the environment belongs to more than
this server.

### How it is put together

Nothing central knows what the settings mean. Each component validates its own, and
[`ConfigurationReport`](../RaindropServer/Configuration/ConfigurationReport.cs) collects what they find, naming each
problem by its setting path.

| Checked by | Covers |
|---|---|
| `ServerConfig.Load` | The file itself: JSON that does not parse, settings this build does not have, values of the wrong kind, `RAINDROP_*` variables that are empty, malformed or misspelled |
| `ServerConfig.Validate` | The certificate and key files, the ranges in `users`, the voice provider's name, obsolete settings, and `anonymousRequestsPerMinute` (negative is an error, 0 a warning) |
| `DatabaseOptions.Validate` | A driver that is installed, a connection string that parses |
| `UserOptions.Validate` | Session, kick and retention windows |
| `ChannelOptions.Validate` | Message and history limits, and the pairs of them that contradict each other |
| `RoleOptions.Validate` | An `everyone` role seeded with permissions that administer the server |
| `VoiceOptions.Validate` | Call size, camera and share limits, join grace and reconcile interval |
| `LiveKitOptions.Validate` | The media server's address and credentials; see [Voice](voice.md#what-is-checked-at-startup) |
| `AttachmentOptions.Validate` | File sizes, extensions, and the limits that contradict each other |
| `NotificationOptions.Validate` | The push gateway's address (https), the timeout, and a gateway set while notifications are off (a warning) |
| `DashboardOptions.Validate` | The dashboard's address and allowed networks; see [Owner dashboard](dashboard.md#who-can-reach-it) |
| `RateLimitOptions.Validate` | A burst below 1, a negative `perMinute` (an error), a very low `perMinute` (a warning) |
| `ServerHostOptions.Validate` | The listening addresses, extra listeners such as the dashboard's (https, on a port of their own), and the certificate against the names they promise |

### Going and looking

Some things can only be found out by asking. After the services are registered and before the port opens, the server
runs every registered [`IStartupCheck`](../RaindropServer/Configuration/IStartupCheck.cs)
(`services.RunRaindropStartupChecksAsync()`), against a container built for the purpose and thrown away afterwards.
This build ships four:

- The media server, `LiveKitStartupCheck`: the host resolves, something answers, it is LiveKit's API, it accepts
  this server's key and secret, and its clock agrees with this one's.
- The attachments folder, `AttachmentStorageStartupCheck`: it can be written to, and the disk has room for the
  largest accepted file.
- The dashboard's account file, `DashboardStartupCheck`: when it exists, it is readable and holds an account. A bad
  one stops the server rather than refusing every sign-in.
- The push gateway, [`PushGatewayStartupCheck`](../RaindropServer/Notifications/PushGatewayStartupCheck.cs): when
  notifications are on with a `pushGatewayUrl`, it asks `<url>v1/health` from this server. Unreachable is a warning.
  An answer that is not a success, is not a push gateway's, or shows no provider is an error. A gateway with only
  one of Apple and Google is a warning. Notifications on with no URL is a warning too: phones are told only while
  the app runs.

Two more things are looked at outside those checks:

- The certificate. One without its private key is an error, since nothing can serve TLS with it. One that has
  expired, is not yet valid (a clock problem) or does not cover an address the server listens on is a warning:
  clients pin the fingerprint and accept it, but anything else validating it will not.
- The key files, `raindrop.pfx` and `server-identity.key`: readable, creatable where they are expected to be
  generated, and not left readable by every account on the machine.

A plugin adds its own check with `services.AddStartupCheck<T>()`. A plugin's options validate themselves by taking a
`ConfigurationReport`, the same way the built-in ones do.

### Checking without starting

`ServerCli check` validates `raindrop.json` and the `RAINDROP_*` variables, runs the four startup checks above,
prints the same report and exits: 0 when the server would start without a problem, 1 when it would not. It starts
nothing, opens no port, does not connect to the database and does not load the certificate, so those two are still
checked only as the server starts. `deploy.sh` [runs it](deployment.md#what-a-deploy-does) on the new image before
replacing the running server.

Both the check and a normal start print a `Notifications:` line: off, on without phone pushes, or on with the
gateway's address.

`ServerCli migrate --script` prints the [schema migrations](database-modules.md#schema-migrations) the configured
database has not applied yet, as SQL with the ledger inserts, and exits 0, or 1 on a problem. It changes nothing.

`ServerCli probe https://localhost:5001` prints a running server's handshake as `key=value` lines.

## The owner console

Once the server is running with a TTY attached, [`ServerCli/Program.cs`](../ServerCli/Program.cs) runs an
interactive console. `quit`, Ctrl-C (`SIGINT`) and `SIGTERM` all stop the server the same way, whether the console is
waiting for a command or for a typed `yes`. A question left open that way counts as a no.

### Commands

The server:

| Command | Does |
|---|---|
| `drivers` | Lists installed database modules and which one is enabled |
| `db` | Shows the active database provider, retention window, schema version and pending migrations |
| `fingerprint` | Prints the TLS and identity fingerprints clients pin |
| `events` | Shows how many clients have the [event stream](events.md) open |
| `voice` | Lists who is in which [voice call](voice.md), whether they are connecting, muted or deafened, and who has a camera on or shares a screen |
| `attachments` | Shows the [attachment](attachments.md) folder, how many files are stored and how much room they take, and uploads waiting to be sent |
| `dashboard` | Shows where the [owner dashboard](dashboard.md) listens and, until it is set up, its setup code |
| `dashboard-reset` | Forgets the dashboard's username and password, signs every browser out and prints a new setup code, after a typed `yes` |
| `purge-plaintext` | Deletes every message stored before end-to-end encryption, and the deleted-message archive, after a typed `yes` |
| `help` | Lists these commands |
| `quit` | Shuts the server down gracefully |

Members and roles:

| Command | Does |
|---|---|
| `roles` | Lists this server's roles and what each grants |
| `grant <user> <role>` | Gives a member a role |
| `revoke <user> <role>` | Takes a role away from a member |
| `reclaim <user>` | Issues a claim code with which a member who lost everything [takes their account back](e2ee.md#reclaiming-an-account), after a typed `yes` |
| `reclaims` | Lists the claim codes waiting to be used (never the codes) |
| `reclaim-cancel <user>` | Withdraws a member's claim code |
| `kick <user> <time>` | [Removes a member](members.md#removing-members-kick-and-ban) for a while (`30m`, `2h`, `3d`, `1w`), after a typed `yes` |
| `ban <user> [reason]` | Bans a member until you lift it, after a typed `yes` |
| `unban <user>` | Lifts a kick or a ban |
| `bans` | Lists the removals in force |
| `invite [uses] [days]` | Makes an [invite](members.md#invites) and prints its code, once |
| `invites` | Lists the invites still usable (never the codes) |
| `invite-revoke <id>` | Withdraws an invite |

[Reported messages](messages.md#reporting-an-encrypted-message):

| Command | Does |
|---|---|
| `reports [all]` | Shows the latest 20 reports, newest first: the open ones, or with `all` every status |
| `report-resolve <id> [note]` | Marks a report resolved, with an optional note |
| `report-dismiss <id> [note]` | Marks a report dismissed, the same way |

`reports` shows each report's status, where the message was (`#channel`, a direct message or a deleted channel), who
closed it and the note, the extensions of its files, and the report id. Closing a report asks for no `yes`;
administrators' screens update.

### How grants work

`grant` and `revoke` go through the running server's own `RoleService` rather than writing to the database directly.
That keeps the in-memory [permission cache](roles-and-permissions.md#resolving-permissions) correct immediately,
instead of only after a restart. Connected clients are told with `member.roles` events, exactly as for the API's
assign and unassign.

They skip every permission check on purpose: whoever sits at the console owns the machine, the database and the
process, so there is nothing left for a permission check to protect. This is the recovery path for a server whose
owner has left, and the only way to grant the very first role on a server with `firstMemberBecomesOwner` turned off.

### Without a TTY

With no TTY attached (a container started without one, for example), the server skips the console and serves until it
receives `SIGINT` or `SIGTERM`. Ctrl-D in a terminal does the same: it ends the console, not the server.

However it is stopped, the server first closes every open event stream with `server_stopping` (status `UNAVAILABLE`),
so clients reconnect rather than guess.

## Related

- [Local development & Docker](local-development-and-docker.md): running Postgres or SQL Server locally, building
  and running the Docker image.
- [Deploying to a server](deployment.md): the server's `.env` and what a deploy checks.
