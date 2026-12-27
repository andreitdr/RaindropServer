# Wire format

Everything a client and this server exchange is protobuf over gRPC, defined in
[RaindropProto](../../RaindropProto/README.md) (`raindrop/v1/*.proto`). This page sums up the encoding, lists
the few places where the server handles something else, and says what is inside an encrypted message.

## Contents

- [Protobuf over gRPC](#protobuf-over-grpc)
- [What is not protobuf, and why](#what-is-not-protobuf-and-why)
- [Inside an encrypted message](#inside-an-encrypted-message)

## Protobuf over gRPC

Every request, response, event and error a client sees is a protobuf message, carried over HTTP/2 inside
TLS 1.3. The server once also negotiated JSON and MessagePack. Both are gone.

RaindropProto's [conventions](../../RaindropProto/docs/conventions.md) set the rules both sides follow. In
short:

- **UUIDs** travel as canonical lower-case strings. Device certificates and attestations sign ids as text, so
  the exact text matters.
- **Times** are `google.protobuf.Timestamp`. The server reads its stores' times as UTC (`Wire.Time`).
- **Opaque crypto blobs** are `bytes`: MLS messages, certificates, signatures, sealed roots and vaults, and
  ciphertext hashes. The server stores and relays most of them unread. It does parse device certificates, to
  verify them, and the cleartext framing of MLS messages ([E2EE](e2ee.md)).
- **Open sets** are strings: permissions, channel types, voice leave reasons, transport names, capabilities
  and plugin event types. A plugin or a newer build can extend these, and a client ignores what it does not
  know.
- **Closed sets** are enums: presence, user state, role kind, attachment kind, upload state, screen share
  kind, report status, removal kind, identity reset reason and push platform. Each has an `*_UNSPECIFIED = 0`,
  and a client treats a value it does not know as that.
- **Errors** are gRPC statuses with details, not response bodies. See [gRPC services](grpc-services.md#errors).
- **Events** are one `oneof`. See [Events](events.md).

## What is not protobuf, and why

Three things the server handles are not Raindrop's protobuf. Each is fixed by a format someone else owns:

| What | Encoding | Why |
|---|---|---|
| Voice signalling relay (`/api/channels/voice/signal`) | LiveKit's WebSocket protocol, with LiveKit's protobuf inside | LiveKit's client SDK speaks it. Raindrop forwards it, pointing loopback ICE candidates at the address the client used ([Voice](voice.md#finding-livekits-address)) |
| Twirp errors from the LiveKit sidecar | JSON `{"code","msg"}` | The Twirp spec writes errors as JSON whatever the request was. Requests and answers are binary protobuf |
| LiveKit access tokens | JWT (base64url JSON) | That is what a JWT is |

Three more uses of JSON are outside the client protocol. `raindrop.json`, the owner's configuration, is a file
on disk. The [owner dashboard](dashboard.md) has JSON routes on a port of its own. The server also talks to a
[push gateway](push-gateway.md) in JSON.

## Inside an encrypted message

The server never sees the plaintext of an end-to-end encrypted message. Only clients read and write it. It is
protobuf as well: `MessagePayload` from RaindropProto's `payload.proto`, behind a `0x02` version byte. Older
clients wrote MessagePack, and clients still read that.

Neither affects the server. It stores the MLS ciphertext around the payload and checks attestations, whose
bytes are built from fields and not from this encoding ([Messages](messages.md)).
