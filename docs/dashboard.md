# Owner dashboard

A web page for the server's owner. It shows whether the server is up and what it is using, the machine or container
it runs on, how many clients are connected and how many accounts it has. The owner can also recover a member's
account, edit roles, remove members, make invites and review reported messages from it, without the console.

It lives in [`RaindropServer.Dashboard/`](../RaindropServer.Dashboard/), a module like the LiveKit one, so the library
keeps knowing no transport.

Clients never see it. It has a port of its own (5002 by default), is never advertised in `GetServerInfo` or the
capabilities, and the client-facing port does not answer any of its routes. Raindrop clients speak only gRPC.

## Contents

- [Turning it on](#turning-it-on)
- [Who can reach it](#who-can-reach-it)
  - [In Docker](#in-docker)
- [Signing in](#signing-in)
  - [First setup](#first-setup)
  - [The account file](#the-account-file)
  - [Sessions and throttling](#sessions-and-throttling)
  - [Changing or forgetting the password](#changing-or-forgetting-the-password)
  - [Browser protections](#browser-protections)
  - [The audit log](#the-audit-log)
- [What it shows](#what-it-shows)
  - [Roles](#roles)
  - [Removing members and invites](#removing-members-and-invites)
  - [The machine](#the-machine)
  - [Inside Docker](#inside-docker)
- [Reported messages](#reported-messages)
- [Recovering an account](#recovering-an-account)
- [API](#api)
- [Tests](#tests)

## Turning it on

The setting is [`dashboard`](configuration.md#dashboard) in `raindrop.json`; the shipped file, which the Docker image
includes, turns it on. On start the server prints where it is and, until it has been set up, a one-time setup code:

```
Dashboard: https://0.0.0.0:5002 (from 127.0.0.0/8, ::1/128, 10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16, fc00::/7, fe80::/10)
Dashboard setup code: 5EW3-HY65-RZGF  — open the dashboard and enter it to choose its username and password.
```

Open `https://<server address>:5002` in a browser. The certificate is the server's own self-signed one, so the browser
warns once. Check its fingerprint against `fingerprint` in the console. In Docker the code is in
`docker compose logs server`.

## Who can reach it

Three layers, each enough on its own to stop a stranger:

1. Its own port. `ServerHost` listens on it as one more [`ServerListener`](../RaindropServer/ServerListener.cs) with the
   same certificate and TLS settings. Its endpoints carry `ListenerScope("dashboard")`: they answer on that port only,
   and nothing else answers there. gRPC and the voice relay are 404 on 5002, and the dashboard is 404 on 5001.
   Validation refuses a dashboard URL on a port clients already use.
2. Allowed networks: `dashboard.allowedNetworks`, a list of CIDR blocks, by default loopback and the private ranges. A
   Kestrel connection middleware closes a connection from anywhere else before the TLS handshake, so it learns nothing,
   not even the certificate. An IPv4 address arriving as IPv6 (`::ffff:…`) is judged as IPv4. An entry with bits set
   past its prefix (`192.168.1.5/24`) is an error rather than silently widened; `0.0.0.0/0` or `::/0` is a warning.
3. Its own [sign-in](#signing-in).

### In Docker

Docker Desktop (macOS, Windows) and Docker's loopback proxy hand the container connections from a gateway address
(`172.17.0.1`, `192.168.65.x`), which is private. There the allowlist sees every client as local, and the sign-in is
what protects the page. Narrow it where it is published instead: set `RAINDROP_DASHBOARD_PUBLISH=192.168.1.10:5002` (a
LAN address) or `127.0.0.1:5002` (reached through an SSH tunnel).

On Linux with Docker's default iptables port mapping the real client address is kept, and the allowlist works as on a
bare machine.

## Signing in

The dashboard has one account of its own, a username and password. It is not a Raindrop account. Those have no
passwords, since clients sign in with a device key, and the dashboard has to keep working for an owner who lost every
device.

### First setup

With no account file, the server makes a code like `XXXX-XXXX-XXXX` at start (12 characters from an alphabet without
look-alikes) and holds it in memory. The first visit asks for it with a new username (1 to 64 characters) and password
(12 to 256). Whoever cannot read the server's output cannot claim the dashboard, however they reached the port. A
restart makes a new code; using it ends it.

### The account file

`dashboard.credentialsPath` is `dashboard-account.json` beside the executable, or `/app/data/dashboard-account.json` in
Docker. It holds the username and a PBKDF2 hash in the `pbkdf2-sha256$…` format of `Pbkdf2PasswordHasher`, which is
still used only for this. It is written atomically with mode `0600`. It is not in the database, so
`database.wipeOnStartup` leaves it alone. A file that cannot be read stops the server at start (a startup check) rather
than refusing every sign-in.

### Sessions and throttling

Sessions are in memory, as Raindrop's are, so a restart signs the browser out. A session is a random 256-bit token in a
`__Host-raindrop-dashboard` cookie (`Secure`, `HttpOnly`, `SameSite=Strict`). It ends after `sessionIdleMinutes` (30)
idle, or 12 hours in all. There are at most 32 browsers; the oldest makes room.

Setup, sign-in and password change are limited to 10 attempts a minute per address (`RequestThrottle.PerMinute`; an IPv6
address counts as its /64, as for the anonymous gRPC calls). This also bounds the CPU a password guesser can make PBKDF2
spend. A refusal is a 429 with a `Retry-After` header (seconds). A wrong username takes as long to refuse as a wrong
password.

### Changing or forgetting the password

Changing the password from the page needs the current one and signs out every other browser.

If you forgot it, `dashboard-reset` in the console (after a `yes`) deletes the account file, signs every browser out and
prints a new setup code. Deleting the file by hand and restarting does the same.

### Browser protections

Every response carries a content security policy that lets the page load nothing but itself and run no inline script,
refuses framing and is never cached. A request that changes something must carry the dashboard's own `Origin`. There is
deliberately no `Strict-Transport-Security`: with a self-signed certificate it would make the browser's warning
impossible to click through.

### The audit log

What the owner does through the page is written to the server's output as `dashboard: …` lines: setup, sign-ins and
failed sign-ins (with the address), password changes, recovery codes issued and cancelled, and changes to roles,
removals, invites and reports. It never holds a password, a code or what a reported message said.

## What it shows

The dashboard has two pages, chosen in its navigation: Overview, described here, and
[Reports](#reported-messages) (`#reports`), with the number of open reports beside it. The page polls every 5 seconds. A
background sampler (`DashboardSampler`) takes a reading every 5 seconds and keeps an hour of them, in memory, for the
charts.

| Card | Shows | From |
|---|---|---|
| Header | Running / reconnecting / not answering, version, uptime | `ServerBuildInfo` (the release version `release.yml` stamps, and the process start) |
| Server process | CPU (share of every core), memory (working set, .NET heap), threads, GC count; an hour of CPU and memory | `ProcessMetrics` |
| Machine or container | See [The machine](#the-machine) and [Inside Docker](#inside-docker) | `HostMetrics` / `ContainerMetrics` |
| Connected clients | Open event streams (one per running client), members online, signed-in sessions, people in voice calls and how many calls; an hour of connected clients | `IEventConnectionRegistry`, `ISessionStore.Count`, `IVoiceStateStore` |
| Accounts | Active, left with data kept, erased | `IUserStore.CountByStatusAsync`, a `COUNT(*)` in the relational stores |
| Server | Version, protocol, start time, .NET, database provider, voice provider, attachments, TLS and identity fingerprints | `ServerIdentity`, the registered options |
| Roles | Every role with its member count, and an editor | `DashboardRoles` over `RoleService` |
| Removed members and invites | Removals in force and invites still usable | `DashboardModeration` over `ModerationService` |
| Storage | Encrypted files and their size, uploads not yet sent, free space on each volume the server writes to | `IAttachmentStore.GetStatisticsAsync`, `DriveInfo` |

"Members online" here counts everybody with an event stream open, including streams a client opened hidden, which do not
make a member online to other members. Kicked and banned members are in none of the Accounts figures.

### Roles

The Roles card, in the Members section, lets the owner edit [roles](roles-and-permissions.md) without a client. It lists
the roles. Opening one shows an editor for its name, with a checkbox per permission, grouped by category. The checkboxes
come from the server's own catalogue (`GET /api/permissions`), so they are exactly what this build knows.

The `owner` role is read-only. The `everyone` role can have its permissions edited but cannot be renamed or deleted.
Deleting any other role asks for confirmation.

The role's members are listed with a remove button, and "give role" finds an account by username or id. The role chips on
an account's card open that role.

The card goes through the `*FromConsoleAsync` methods of `RoleService`, so the built-in role rules, unique names and the
last-owner guard still apply and the same role events are published. Every change is written to the audit log.

### Removing members and invites

The Removed members and invites card lets the owner [kick, ban and invite](members.md#removing-members-kick-and-ban)
without a client.

- It lists the bans and kicks in force (member, until when, reason), each with "Let back in".
- It lists the invites still usable (created, expiry, uses against the maximum), each with "Withdraw".
- "Make an invite" takes a number of people and days, and shows the code once, with a copy button.
- Kick and Ban controls appear under an active account found in the [recovery lookup](#recovering-an-account).

It goes through the `*FromConsoleAsync` twins of `ModerationService`. Permission checks are skipped, but the other rules
(never an owner, never a member holding more) still apply, and every change is written to the audit log. The console has
`kick`, `ban`, `unban`, `bans`, `invite`, `invites` and `invite-revoke`.

### The machine

On a machine of its own the server shows the operating system, kernel, architecture, processor and core count, CPU in
use, memory in use against the total, load average (Linux and macOS) and how long the machine has been up. .NET offers
none of this, so each platform has a reader:

- Linux: `/proc/stat`, `/proc/meminfo` (`MemAvailable`), `/proc/loadavg`, `/proc/uptime`, `/proc/cpuinfo`,
  `/etc/os-release`.
- macOS: `host_statistics` / `host_statistics64` (CPU ticks, free + inactive + speculative pages), `sysctlbyname`
  (`hw.memsize`, `kern.boottime`, `machdep.cpu.brand_string`, `kern.osproductversion`), `getloadavg`.
- Windows: `GetSystemTimes`, `GlobalMemoryStatusEx`.

### Inside Docker

When the server runs in a container only the container is shown, under a "Running inside Docker" banner. The owner cannot
act on the machine underneath from here, and what a container sees of it is misleading. `ContainerDetector` decides once
at start:

- Docker, when `/.dockerenv` exists (Docker makes it in every container) or the process's cgroup names Docker
  (`/docker/<id>`, `docker-<id>.scope`). It deliberately does not look at the mount table: a machine that merely runs
  Docker has `/var/lib/docker` mounts in its own.
- Another container (Podman, Kubernetes), when only .NET's images say so: `DOTNET_RUNNING_IN_CONTAINER=true`.

The container card reads the cgroup, either v2 (`cpu.max`, `cpu.stat`, `memory.current`, `memory.max`, `pids.*`) or v1
(`cpu.cfs_quota_us`, `cpuacct.usage`, `memory.usage_in_bytes`, `memory.limit_in_bytes`). It shows the container id (from
the mount of its own `/etc/hostname`), hostname, image OS, how long it has run, CPU used against its limit, memory
against its limit, processes, and network traffic (`/proc/net/dev`, loopback excluded). Where there is no limit it says
"No limit".

The Docker socket is not mounted, because it would give the server root on the host. The image name and labels are
therefore not shown.

## Reported messages

The Reports page is the owner's view of the [reported messages](messages.md#reporting-an-encrypted-message), like the
console's `reports`. It lists the Open or Closed reports a page at a time, newest reported first. Each has the reporter's
and author's usernames, where the message was, the reason and the revealed text. The text of direct messages is shown
too, as the console does.

A report of a message with files also lists each one's extension and size and whether it can still be opened
(`files: [{extension, bytes, canOpen}]`). The key is never sent here and the dashboard cannot open a file: an
administrator does that in the app.

Each report can be:

- resolved or dismissed, with an optional note, or reopened
- deleted, meaning the message itself, through `TextChannelService.DeleteFromConsoleAsync`. This is not offered for a
  direct message, or for one that is already gone.
- answered by removing its author, through the same removal as the
  [removed members card](#removing-members-and-invites). Kick is offered only while the author is active, and nothing
  for an author already removed, so a kick cannot replace a ban.

None of delete, kick or ban closes the report; the card then offers "Mark resolved".

The page follows the 5-second status poll. When the open count changes (`openReports` in `GET /api/status`, null when
the database driver cannot count), it reads the list again, but not while a note is being written.

It uses `MessageReportService.ListFromConsoleAsync` and `ResolveFromConsoleAsync`, so no permission is checked. Changes
are written to the audit log by report id, never with the text or the note.

## Recovering an account

This is the console's [`reclaim`](e2ee.md#reclaiming-an-account) in a browser, for a member who lost every device and
their recovery words. It issues the same one-time `RDC1-<account id>-<secret>` claim code, which the member's new
identity redeems when it joins.

1. The member gives the owner their username or account id (with or without an `@`).
2. The owner looks it up. To be sure it is the right account, the card shows the username, id, whether they are active
   or left with data kept, when they joined and last signed in, their roles, how many devices are registered, whether
   they are online, and whether a code is already waiting. Erased accounts, kicked or banned members and unknown names
   are "No member here".
3. "Issue a recovery code" asks for confirmation and spells out the consequences: their devices are signed out, every
   member sees their safety number change, and old messages stay unreadable. It then shows the code once, with its
   expiry (a day) and a copy button. Issuing another replaces it; a restart forgets it.
4. "Codes waiting to be used" lists every outstanding code (member, issued, works until), never the code itself, with
   "Cancel code" to withdraw one given to the wrong person or no longer needed.

The console has the same: `reclaim <user>`, `reclaims` to list, `reclaim-cancel <user>`.

## API

Everything is JSON, on the dashboard's port and scoped to it. A refusal is `{ "code", "message" }` with an HTTP status for
its kind: 400, 401, 403 `cross_origin`, 404, 409, or 429 `rate_limited` with a `Retry-After` header in seconds.

Every request that is not a `GET` or `HEAD` also needs the dashboard's own `Origin`.

The page and signing in:

| Method and path | Needs | Does |
|---|---|---|
| `GET /`, `/app.js`, `/app.css` | nothing | The page, embedded in the assembly |
| `GET /api/state` | nothing | `{ setUp, signedIn, username }` |
| `POST /api/setup` | setup code | `{ code, username, password }` → creates the account, signs in |
| `POST /api/login` | nothing | `{ username, password }` → signs in |
| `POST /api/logout` | nothing | Signs this browser out |
| `POST /api/password` | session | `{ currentPassword, newPassword }` |

Status and account recovery:

| Method and path | Needs | Does |
|---|---|---|
| `GET /api/status` | session | Everything the Overview shows, read now |
| `GET /api/history?since=` | session | The sampler's readings, all of the last hour or those after `since` |
| `GET /api/accounts/lookup?q=` | session | One account by username or id |
| `POST /api/accounts/{id}/recovery` | session | Issues a recovery code; the only response that carries one |
| `GET /api/recoveries` | session | Outstanding codes, without the codes |
| `DELETE /api/recoveries/{id}` | session | Cancels one |

Roles:

| Method and path | Needs | Does |
|---|---|---|
| `GET /api/permissions` | session | The permission catalogue: name, title, category, summary |
| `GET /api/roles` | session | Every role, each `{ role, members }` with `members` a count |
| `GET /api/roles/{id}` | session | `{ role, members: [{ userId, username }] }` |
| `POST /api/roles` | session | `{ name, permissions?, position? }` → creates a role |
| `PATCH /api/roles/{id}` | session | Any of `name`, `permissions`, `position`; an absent field is kept, an empty `permissions` list clears them |
| `DELETE /api/roles/{id}` | session | Deletes the role and takes it from everyone |
| `POST /api/accounts/{userId}/roles/{roleId}` | session | Gives the account the role |
| `DELETE /api/accounts/{userId}/roles/{roleId}` | session | Takes it away |

Reports, removals and invites:

| Method and path | Needs | Does |
|---|---|---|
| `GET /api/reports?tab=open\|closed&before=` | session | `{ reports, nextCursor }`, a page of reports, newest reported first |
| `POST /api/reports/{id}/status` | session | `{ status: "resolved" \| "dismissed" \| "open", note }` |
| `DELETE /api/reports/{id}/message` | session | Deletes the reported message; it takes the report's id, so only reported messages can be reached |
| `GET /api/bans` | session | Removals in force |
| `POST /api/accounts/{id}/removal` | session | `{ kind: "kick" \| "ban", hours, reason }` → removes an account (`hours` for a kick); also used for a report's author |
| `DELETE /api/accounts/{id}/removal` | session | Lets the account back in |
| `GET /api/invites` | session | Invites still usable, without the codes |
| `POST /api/invites` | session | `{ maxUses, days }` → makes an invite; the only response that carries its code |
| `DELETE /api/invites/{id}` | session | Withdraws one |

## Tests

- `DashboardTests.cs` covers:
  - the allowlist, the options and the listener's validation
  - the account: setup, sign-in, idle and absolute session limits, password change, reset, an unreadable file
  - the `/proc` and cgroup v1/v2 readers and Docker detection, against files written the way the kernel writes them
  - the whole dashboard over `TestServer`, with a startup filter simulating the listener's port: which port answers what,
    nothing before sign-in, a forged origin refused, the counts matching what was registered, and issuing, listing and
    cancelling a recovery code that the server then accepts
  - the reports over HTTP, paging, a forged origin, and the audit log never holding the text
- `RoleTests.cs` has `DashboardRoleTests`: the role endpoints refuse without a sign-in or the dashboard's own origin, and
  the owner creates, edits, assigns and deletes a role through them.
- `MessageReportTests.cs` has the administrator-only rules and `CountAsync` on every database, `ReportFilesTests.cs` the
  reported files, and `MessagePinTests.cs` the owner's deletion from outside an account.
- `DeviceAuthTests.cs` covers issuing by account id, listing, cancelling and lapsing against real `CompleteAuth`
  redemptions.
