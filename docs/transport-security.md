# Transport security

How clients connect to a server safely: TLS, the certificate and its pinned fingerprint, and the identity key
that lets the certificate change. End-to-end encryption is a separate layer on top, covered in [E2EE](e2ee.md).

## Contents

- [TLS everywhere](#tls-everywhere)
  - [Protocol versions](#protocol-versions)
  - [It cannot be switched off](#it-cannot-be-switched-off)
- [Certificates and pinning](#certificates-and-pinning)
  - [Self-signed certificates and fingerprint pinning](#self-signed-certificates-and-fingerprint-pinning)
  - [The server identity key: changing the certificate without breaking pins](#the-server-identity-key-changing-the-certificate-without-breaking-pins)
- [Consequences](#consequences)
- [LiveKit](#livekit)
- [What TLS does not cover](#what-tls-does-not-cover)
- [Configuration](#configuration)

## TLS everywhere

There is no plain-HTTP mode. `ServerHost` configures Kestrel with the server's certificate and enables both
HTTP/2 and HTTP/1.1, negotiated by ALPN per connection.

- **HTTP/2** carries everything a client says: every [gRPC](grpc-services.md) call and the event stream,
  multiplexed over one connection.
- **HTTP/1.1** remains for the voice signalling relay's WebSocket, which LiveKit's client SDK opens as an
  ordinary upgrade (dart:io cannot open a WebSocket over HTTP/2).

### Protocol versions

The server accepts **TLS 1.3 only**. TLS 1.3 removes every legacy cipher and always provides forward secrecy. Set
`tls.allowTls12` to also accept 1.2 for an older client you cannot update. On Linux, TLS 1.2 is then limited to
ECDHE key exchange with AEAD ciphers (AES-GCM, ChaCha20-Poly1305), matching what 1.3 guarantees. Elsewhere the
operating system's defaults apply.

macOS is the exception. .NET serves TLS there through Apple's SecureTransport, which cannot serve TLS 1.3. On
macOS the server allows 1.2 and 1.3 and says so at startup. For a 1.3-only server, run it on Linux (for example
the Docker image) or on Windows.

### It cannot be switched off

Clients pin this server's certificate, or one its identity key vouches for, and speak gRPC over HTTP/2 to it. TLS
therefore has to end at the server:

- `tls.enabled: false` (or `RAINDROP_TLS_ENABLED=false`) is a startup error.
- So is an `http://` listening URL.
- A reverse proxy in front of the server must pass TLS through untouched (TCP or SNI passthrough) and never
  terminate it.

## Certificates and pinning

### Self-signed certificates and fingerprint pinning

Raindrop servers are self-hosted on whatever address their owner has, and most will never have a CA-issued
certificate. [`ServerCertificate`](../RaindropServer/Security/ServerCertificate.cs) generates a self-signed one on
first start and saves it. It is ECDSA P-256 and valid for ten years. An existing RSA certificate on disk keeps
loading unchanged.

A self-signed certificate encrypts the connection but proves nothing about who is on the other end, so clients are
expected to pin its fingerprint:

- A client already stores a per-server GUID (see the client's
  [connecting-to-a-server doc](../../RaindropClient/docs/connecting-to-a-server.md)).
- It stores the server's SHA-256 fingerprint alongside that GUID the first time it connects (trust on first use).
- It refuses to continue if the fingerprint ever changes, unless the
  [identity key](#the-server-identity-key-changing-the-certificate-without-breaking-pins) vouches for the new one.

This is the trust model SSH uses for host keys. Point `tls.certificatePath` at a CA-issued PFX instead (see
[Configuration](configuration.md#tls)) and clients can verify it normally, without pinning anything.

The fingerprint is:

- printed at server startup
- available from the `fingerprint` console command (see [Configuration](configuration.md#the-owner-console))
- served by `ServerService.GetServerInfo`, which needs no session

### The server identity key: changing the certificate without breaking pins

A certificate pinned on first use would lock every client out the moment it changed. The server therefore also
keeps a long-lived **identity key**, an ECDSA P-256 key stored in `server-identity.key`. It is generated on first
start with owner-only permissions, and `tls.identityKeyPath` sets its path. Its
[`ServerIdentityKey`](../RaindropServer/Security/ServerIdentityKey.cs) signs the fingerprint of whatever
certificate the server presents. `GetServerInfo` returns:

| Field | Contents |
|---|---|
| `identity_key` | The uncompressed public point (`0x04‖X‖Y`, 65 bytes) |
| `tls_binding_signature` | An ECDSA-SHA256 signature, `r‖s` (64 bytes), over `"raindrop/tls-binding/v1\n"` + the fingerprint in lower-case hex without separators |
| `capabilities` | Includes `tls.identity-binding.v1` when the above are present |

A client pins the identity key next to the fingerprint. If the fingerprint later stops matching, the client makes
one unauthenticated `GetServerInfo` call and accepts the new certificate only if the pinned identity key signed
the certificate that the TLS handshake actually presented. Otherwise the mismatch stands.

To replace the certificate (renewal, moving to a CA-issued one, recovering from a leaked TLS key), replace
`raindrop.pfx` and restart. The server signs the new fingerprint at startup. The console's `fingerprint` command
prints both fingerprints, the certificate's and the identity key's.

The same identity key is part of what a device signs when it [signs in](users.md#signing-in-with-a-device-key),
so without it nobody can sign in.

## Consequences

1. **The identity key must persist, and should be backed up.** Losing it makes the server a stranger to every
   client, just as losing the certificate did before identity keys existed. The certificate itself can be
   replaced. In the Docker setup, both files live on a mounted volume.
2. **Nothing sensitive goes in a URL or a header.** Every id and username a client sends travels inside a
   protobuf request body. The only credential in metadata is the session token (`authorization`), and the only
   URL that carries one is the voice relay's, which is LiveKit's short-lived token.

## LiveKit

Raindrop reaches LiveKit's API over `voice.livekit.apiUrl`. Plain `http://` is accepted only for a loopback
address or a single-label host name (a Docker service such as `livekit`). Anything further away must be
`https://`.

The API secret must be at least 32 characters. LiveKit's `--dev` secret is refused, as are placeholders and
secrets with little variety, unless `voice.livekit.allowWeakSecret` is set for a throwaway local server.

`docker-compose.yml` runs LiveKit from [`livekit.yaml`](../livekit.yaml) with its keys taken from `.env`, and not
in `--dev` mode. That file also has a commented-out TURN-over-TLS section for clients on networks that block UDP.

## What TLS does not cover

TLS protects the connection. Keeping messages and calls from the server's owner is the job of end-to-end
encryption, a layer on top of it (see [E2EE](e2ee.md)). Messages and calls both have it. What the server can still
read is [metadata](e2ee.md#what-stays-visible-to-the-server), and messages from before the switch.

The same two layers apply to voice. A client's LiveKit signalling connection is relayed through this server
(`/api/channels/voice/signal/rtc`), so it uses the same pinned certificate and no second certificate is needed.
The audio is DTLS-SRTP to the LiveKit server, and inside that, each frame is encrypted end to end with a key from
the voice channel's MLS group. LiveKit forwards frames it cannot decrypt. See
[Voice](voice.md#end-to-end-encrypted-calls).

## Configuration

See [Configuration](configuration.md#tls) for the full `tls` section and the `RAINDROP_TLS_*` environment variable
overrides.
