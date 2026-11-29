# Push gateway

`PushGateway/` is a small, stateless ASP.NET Core service that forwards push notifications to
Apple's push service (APNs) and to Firebase Cloud Messaging (FCM). **A server pushes to phones only
through the gateway its owner names** — on the owner's own domain — and only while the owner has turned
notifications on ([Notifications](notifications.md#the-owners-switch)). Each server names its own, and
clients register with whichever one the server they joined names; nothing about gateways is built into
the app.

## Why it exists

APNs and FCM only accept pushes signed with the credentials of the app that registered the device: the
app's `.p8` key and Firebase service account. So the gateway that holds them can push only to builds of
that app (the same Firebase project, the same Apple team and bundle id), and the server, which holds no
such credentials, sends its pushes through the gateway instead, as Matrix servers do through Sygnal. An
owner runs a gateway with the credentials of the app their members install, or names one they trust
that has them.

The gateway is built so that it learns almost nothing:

- **Raindrop servers never see raw device tokens.** A phone registers its APNs or FCM token with the
  gateway and gets back a *gateway token*: the platform, app id and device token sealed with
  AES-256-GCM under the gateway's own secret. That sealed token is what the phone gives its Raindrop
  servers. A server cannot read it, change it, or make one up.
- **The gateway never sees message content.** The Raindrop server encrypts each payload to the device
  (AES-GCM) before it sends it. The gateway passes it on as opaque base64 under the key `rd`. It never
  learns the message text, the sender or the channel.
- **Nothing is stored.** There is no database. A gateway token carries everything needed to deliver
  a push to its device.
- **Nothing sensitive is logged.** Payloads and device, gateway and access tokens are never written to
  a log. The HTTP clients that talk to APNs and FCM have their logging handlers removed, because an
  APNs request URI ends in the device token. A failed push logs only the provider, the upstream status
  and the provider's short reason code. A test checks this (`Nothing_logged_ever_holds_a_token_or_a_payload`).

What the gateway *can* see: which source IP pushes to which device, and when. Run it somewhere you
would trust with that metadata.

## HTTP API

Every request and response body is JSON. A refusal is always `{"error": "<code>"}`.

### `POST /v1/register`

The phone calls this itself, directly, with the token its platform gave it.

```json
{ "platform": "apns", "platform_token": "a1b2…", "app_id": "com.example.raindrop" }
```

| Field | Rules |
|---|---|
| `platform` | `"apns"` or `"fcm"` |
| `platform_token` | APNs: hex, 32–400 characters, even length; it is stored lower-case. FCM: 16–4096 characters from `A–Z a–z 0–9 - _ : .` |
| `app_id` | The bundle id or Android package name: dot-separated labels of letters, digits, `-` and `_`, at most 255 bytes. For APNs it must equal `apns.bundleId`. |

Answers `200 {"gateway_token": "<base64url>"}`. Registering the same device twice gives two different
gateway tokens, because the nonce is random. Both work, and both count against that device's one rate
limit.

### `POST /v1/push`

Raindrop servers call this.

```json
{ "gateway_token": "…", "payload": "<base64>", "collapse_id": "…", "kind": "message" }
```

| Field | Rules |
|---|---|
| `gateway_token` | What `/v1/register` returned |
| `payload` | Standard base64, 1 to **2048 decoded bytes**. It is forwarded in canonical form. |
| `collapse_id` | Optional. At most 64 printable ASCII characters with no spaces (the `apns-collapse-id` limit). |
| `kind` | `"message"` (a visible notification) or `"clear"` (a silent push that withdraws notifications already shown) |

Answers `200 {"status": "sent"}` once the platform has accepted the push.

### `GET /v1/health`

Answers `200 {"apns": true, "fcm": false}`, showing which providers are configured.

### Status codes

| Status | `error` | Meaning | What a Raindrop server should do |
|---|---|---|---|
| 200 | — | Accepted by APNs or FCM | — |
| 400 | `invalid_request` | The body is not the expected JSON object | Fix the caller |
| 400 | `invalid_platform`, `invalid_platform_token`, `invalid_app_id`, `unknown_app` | Registration refused | (phone) do not retry as is |
| 400 | `invalid_gateway_token` | The token was not sealed by this gateway, was changed, or was sealed under an earlier secret | Drop the registration; the phone registers again |
| 400 | `invalid_kind`, `invalid_payload`, `invalid_collapse_id` | Push refused before anything was sent | Fix the caller |
| 410 | `unregistered` | The platform says the device token is gone or invalid | **Drop the registration** |
| 413 | `payload_too_large` | The payload is over 2048 decoded bytes | Send less |
| 413 | `request_too_large` | The body is over 16 KiB | Send less |
| 415 | `unsupported_media_type` | The body is not `application/json` | Fix the caller |
| 429 | `rate_limited` | A per-IP or per-device limit was hit; `Retry-After` gives the wait in seconds | Wait, then retry |
| 502 | `upstream_failed` | APNs or FCM failed, refused for another reason, or could not be reached | Retry later with backoff |
| 503 | `provider_unavailable` | This gateway has no credentials for that platform | Do not retry |

Two upstream answers are kept at **502 on purpose, not 410**. APNs `DeviceTokenNotForTopic` and FCM
`SENDER_ID_MISMATCH` are what *every* token gets when the gateway is configured with the wrong bundle
id or Firebase project. Answering 410 would make every Raindrop server forget every device because of
one configuration mistake.

## What goes upstream

### APNs

HTTP/2 to `https://api.push.apple.com/3/device/<token>`, or `api.sandbox.push.apple.com` when
`apns.sandbox` is set, using token-based authentication. The provider token is an ES256 JWT with
`{"alg":"ES256","kid":<keyId>}` and `{"iss":<teamId>,"iat":<now>}`, signed with the `.p8` key. It is
reused for 50 minutes. Apple refuses tokens older than an hour and refreshes more frequent than every
20 minutes. After `ExpiredProviderToken` the token is replaced, but only if it is at least 20 minutes
old.

| | `message` | `clear` |
|---|---|---|
| `apns-push-type` | `alert` | `background` |
| `apns-priority` | `10` | `5` (Apple requires it for background pushes) |
| `apns-topic` | `apns.bundleId` | `apns.bundleId` |
| `apns-collapse-id` | `collapse_id`, if given | — |
| body | `{"aps":{"alert":{"body":"New message"},"mutable-content":1,"thread-id":<collapse_id>},"rd":<payload>,"kind":"message"}` | `{"aps":{"content-available":1},"rd":<payload>,"kind":"clear"}` |

`mutable-content` wakes the app's Notification Service Extension. The extension decrypts `rd` and
replaces the placeholder "New message" before anything is shown. iOS delivers background pushes when it
chooses, and may throttle them.

Mapped to **410**: HTTP 410 from Apple (`Unregistered`, `ExpiredToken`) and `400 BadDeviceToken`.
A sandbox token sent to production, or the reverse, gets `BadDeviceToken`. Run separate gateways for
development and production builds.

### FCM

The service account's RS256 assertion (`iss` = `client_email`, `scope`
`https://www.googleapis.com/auth/firebase.messaging`, `aud` = `token_uri`, valid for one hour) is
exchanged at `token_uri` for an access token. The access token is cached until five minutes before it
expires, and dropped after a 401. Then:

```
POST https://fcm.googleapis.com/v1/projects/<projectId>/messages:send
{"message":{"token":<token>,"data":{"rd":<payload>,"kind":<kind>,"collapse_id":<collapse_id>},"android":{"priority":"HIGH"}}}
```

The message is data-only, with no `notification` block, so the app's own handler decides what to show.
`collapse_id` is omitted when the request has none.

Mapped to **410**: FcmError `UNREGISTERED`, and `INVALID_ARGUMENT` when the violation is on
`message.token` (or the message names the registration token). An `INVALID_ARGUMENT` on any other
field is a 502, because it is the gateway's own fault.

## Rate limits

Every limit uses a sliding one-minute window in six segments, with no queue (`Microsoft.AspNetCore.RateLimiting`
and `System.Threading.RateLimiting`).

| Setting | Default | Counts |
|---|---|---|
| `rateLimits.registerPerIpPerMinute` | 20 | `/v1/register` calls per source address |
| `rateLimits.pushPerIpPerMinute` | 6000 | `/v1/push` calls per source address. A large Raindrop server pushes for all its members from one address, so this is generous. |
| `rateLimits.pushPerTokenPerMinute` | 60 | Pushes per **device**. The key is a SHA-256 of platform, app id and device token, so registering again for a new gateway token gets no extra allowance. |

An IPv6 caller is counted by its /64. Behind a proxy, list the proxy in `trustedProxies` so that
`X-Forwarded-For` is believed. Otherwise every caller counts as the proxy. A refusal is `429` with
`Retry-After`: the limiter's figure when it gives one, otherwise one window segment (10 s).

## Configuration

The settings are read from the `Gateway` section of `appsettings.json` next to the executable. Each one
can be overridden by an environment variable, which is how the container is configured. Paths are
relative to the executable. Before anything listens, the gateway checks every setting and lists all the
problems at once. A `RAINDROP_GATEWAY_*` variable it does not recognise, or one that is set but empty,
produces a startup warning. A provider whose settings are all empty is not configured: the gateway
runs without it and answers 503 for its platform. A provider that is only partly configured stops the
gateway from starting. The key files are loaded at startup, so a bad key also stops it then rather than
at the first push.

| Setting | Variable | Notes |
|---|---|---|
| `urls` | `RAINDROP_GATEWAY_URLS` | Semicolon-separated. Default `http://0.0.0.0:8080`: TLS ends at your proxy or load balancer. |
| `secret` | `RAINDROP_GATEWAY_SECRET` | **Required.** 32 random bytes as base64 (`openssl rand -base64 32`). |
| `apns.keyId` | `RAINDROP_GATEWAY_APNS_KEY_ID` | 10 characters, from the Apple developer portal |
| `apns.teamId` | `RAINDROP_GATEWAY_APNS_TEAM_ID` | 10 characters |
| `apns.keyPath` | `RAINDROP_GATEWAY_APNS_KEY_PATH` | The `AuthKey_XXXXXXXXXX.p8` file |
| `apns.bundleId` | `RAINDROP_GATEWAY_APNS_BUNDLE_ID` | The `apns-topic`, and the only `app_id` that APNs registrations may use |
| `apns.sandbox` | `RAINDROP_GATEWAY_APNS_SANDBOX` | `true` for development-signed builds |
| `fcm.serviceAccountPath` | `RAINDROP_GATEWAY_FCM_SERVICE_ACCOUNT_PATH` | The service account's JSON key, with permission to send FCM messages |
| `fcm.projectId` | `RAINDROP_GATEWAY_FCM_PROJECT_ID` | Optional. Taken from the key file's `project_id` when empty. |
| `rateLimits.*` | `RAINDROP_GATEWAY_REGISTER_PER_IP_PER_MINUTE`, `…_PUSH_PER_IP_PER_MINUTE`, `…_PUSH_PER_TOKEN_PER_MINUTE` | 1 to 1,000,000 |
| `trustedProxies` | `RAINDROP_GATEWAY_TRUSTED_PROXIES` | Comma-separated addresses or CIDR networks |

**The secret is the gateway's identity.** Every gateway token opens only under the secret it was
sealed with. Every replica must have the same value, and the value must not change. There is no key
rotation yet: a new secret makes every outstanding token `invalid_gateway_token`, and every phone must
register again. Keep the secret, the `.p8` key and the service-account file out of source control and
out of the image.

## Running it

```bash
dotnet run --project PushGateway
```

```bash
docker build -f PushGateway/Dockerfile -t raindrop-push-gateway .
```

```bash
docker run -p 8080:8080 -v /srv/gateway/keys:/app/keys:ro \
  -e RAINDROP_GATEWAY_SECRET="$(cat /srv/gateway/secret)" \
  -e RAINDROP_GATEWAY_APNS_KEY_ID=ABC123DEFG -e RAINDROP_GATEWAY_APNS_TEAM_ID=TEAM123456 \
  -e RAINDROP_GATEWAY_APNS_KEY_PATH=/app/keys/AuthKey_ABC123DEFG.p8 \
  -e RAINDROP_GATEWAY_APNS_BUNDLE_ID=com.example.raindrop \
  -e RAINDROP_GATEWAY_FCM_SERVICE_ACCOUNT_PATH=/app/keys/service-account.json \
  raindrop-push-gateway
```

Unlike the server's Dockerfile, the gateway's needs no RaindropProto build context. `release.yml`
publishes self-contained `PushGateway-<version>-<rid>` archives next to the server's, and `ci.yml`
runs a `dotnet publish` of it on every push.

### Beside the server, on the owner's own Docker host

This is for an owner who runs the gateway on the same Docker host as their server, on their own
domain. The gateway holds the push credentials of the app the owner's members install, so it can push
only to that app. The server uses it only while the owner has turned notifications on
([Notifications](notifications.md#the-owners-switch)).

`docker-compose.yml` has a `pushgateway` service in the opt-in `push` profile. It reads its settings
from `data/push/gateway.env` and mounts `data/push` read-only at `/app/keys`, and publishes plain HTTP
on port 5003 (`RAINDROP_GATEWAY_PUBLISH` to narrow it) for a reverse proxy to put TLS in front of.
`push-setup.sh` sets up the gateway's credentials from a Mac. With no arguments it explains each step
and asks, with links, for the Firebase service account and/or the APNs key (and team id, and whether
the build is a sandbox one); the flags answer without asking:

```bash
./push-setup.sh --fcm-service-account ~/Downloads/<project>-firebase-adminsdk-….json
```

```bash
./push-setup.sh --apns-key ~/Downloads/AuthKey_ABCDE12345.p8 --apns-team-id TEAMID1234 --apns-sandbox
```

It reads where to go from `deploy.local.env` (written by `deploy.sh`), `DEPLOY_*` or `--host`, `--user`
and `--dir`; nothing is built in. It checks the files, copies them into `data/push` (through a throwaway
container, since Docker owns `data/`), writes `gateway.env` with a secret generated once and kept on
every later run, and keeps the provider a run leaves out as it was. The iOS bundle id is read from
`../RaindropClient`'s Xcode project when that is there, else asked for (`--apns-bundle-id`).

It does **not** touch the server's `.env`: whether the server uses the gateway, and at which address, is
the server's own setup. `push-setup.sh` ends by telling you to point a domain and a reverse proxy at the
host's port 5003 (nginx proxy manager or Caddy, with a Let's Encrypt certificate), and then to run
`./deploy.sh --setup`, which asks for the gateway's URL, checks that `<url>v1/health` answers as a
gateway, and stores it as `RAINDROP_NOTIFICATIONS_PUSH_GATEWAY_URL` in the server's `.env`
([Deploying](deployment.md#the-server-setup-notifications)). `deploy.sh` starts the gateway whenever
`data/push/gateway.env` exists, and hands the URL to the server through the override it writes. At every
start the server asks the same health endpoint ([Configuration](configuration.md#going-and-looking)).

## Code map

| File | What it does |
|---|---|
| `Program.cs` | Loads and checks the options, then runs the app |
| `GatewayApp.cs` | Registers services, HTTP clients (APNs HTTP/2 only, no logging handlers), forwarded headers and Kestrel limits, then maps the endpoints |
| `GatewayEndpoints.cs` | `/v1/register`, `/v1/push`, `/v1/health`, request validation, outcome → status |
| `GatewayOptions.cs` | Settings, `RAINDROP_GATEWAY_*` overrides, `Validate()` |
| `GatewayRateLimits.cs` | Per-IP middleware policies and the per-device limiter |
| `Tokens/GatewayTokenSealer.cs` | The gateway-token format: `version ‖ nonce ‖ ciphertext ‖ tag`, with AES-256-GCM over `platform ‖ len ‖ app id ‖ token` |
| `Apns/ApnsJwtSigner.cs`, `Apns/ApnsSender.cs` | The ES256 provider token, the request, the error mapping |
| `Fcm/FcmServiceAccount.cs`, `Fcm/FcmAccessTokenSource.cs`, `Fcm/FcmSender.cs` | The service-account key, the OAuth2 JWT-bearer exchange, the v1 request, the error mapping |

Tests are in `PushGateway.Tests/`. They host the gateway in memory on `TestServer`, with fake APNs, FCM
and OAuth handlers and a manual clock. They cover sealing round trips and rejection of every changed
byte, the shape of both JWTs, the request shape for both providers, the upstream → status mapping, the
payload and body limits, the per-device, per-IP and trusted-proxy rate limits, configuration and
overrides, and the absence of secrets from logs.
