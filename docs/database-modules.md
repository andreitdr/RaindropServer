# Database modules

A database module is an assembly that teaches the server to store its data in one kind of database. This page
covers the contract a module implements, how the server finds modules, the SQL code the shipped ones share, the
tables, and how the schema changes over time.

## Contents

- [The contract](#the-contract)
  - [Stores](#stores)
  - [Factories that refuse by default](#factories-that-refuse-by-default)
  - [Schema methods](#schema-methods)
- [Discovery](#discovery)
- [The relational store family](#the-relational-store-family)
  - [The three shipped drivers](#the-three-shipped-drivers)
  - [Shared SQL](#shared-sql)
  - [Limiting rows](#limiting-rows)
  - [Locking a row that will be changed](#locking-a-row-that-will-be-changed)
  - [Binding byte arrays](#binding-byte-arrays)
- [Adding a driver](#adding-a-driver)
- [Schema](#schema)
  - [All the tables](#all-the-tables)
  - [Roles and permissions](#roles-and-permissions)
  - [Voice mutes](#voice-mutes)
  - [Deleted messages](#deleted-messages)
  - [End-to-end encryption](#end-to-end-encryption)
  - [Attachments](#attachments)
  - [Notifications](#notifications)
  - [Design choices](#design-choices)
- [Schema migrations](#schema-migrations)
  - [Adding a migration](#adding-a-migration)
  - [The migrations so far](#the-migrations-so-far)
  - [The ledger](#the-ledger)
  - [At startup](#at-startup)
  - [SQLite](#sqlite)
  - [Third-party drivers](#third-party-drivers)
  - [Tests](#tests)
- [Related](#related)

## The contract

[`IDatabaseDriver`](../RaindropServer/Data/IDatabaseDriver.cs) is everything a module implements: a `Name`, a
factory for each store, and the methods that create, migrate and reset the schema.

### Stores

| Area | Stores |
|---|---|
| Core | `IUserStore`, `IChannelStore`, `IRoleStore`, `ITextMessageStore`, `IDeletedMessageStore`, `IVoiceMuteStore` |
| End-to-end encryption | `IDeviceStore`, `IIdentityVaultStore`, `IAuthenticatorStore`, `IRecoveryStore`, `IIdentityReplacementStore`, `IMlsGroupStore`, `IKeyPackageStore`, `IWelcomeStore` |
| Messages | `IMessageReportStore`, `IMessageUpdateStore`, `IMessagePinStore`, `IAttachmentStore` |
| Channels | `IChannelLayoutStore`, `IMemberBlockStore` |
| Members | `IMemberProfileStore`, `IServerBanStore`, `IInviteStore` |
| [Notifications](notifications.md) | `IReadMarkerStore`, `INotificationMuteStore`, `IPushTargetStore` |

### Factories that refuse by default

Every module has to implement the core factories, `CreateDeletedMessageStore` included. That one was added with
the deleted-message archive, so a third-party driver that implements the interface directly, rather than deriving
from `RelationalDatabaseDriver`, has to add it.

All the other factories have a default implementation that throws `NotSupportedException`: `CreateDeviceStore`,
`CreateIdentityVaultStore`, `CreateAuthenticatorStore`, `CreateRecoveryStore`, `CreateIdentityReplacementStore`,
`CreateMlsGroupStore`, `CreateKeyPackageStore`, `CreateWelcomeStore`, `CreateMessageReportStore`,
`CreateMessageUpdateStore`, `CreateMessagePinStore`, `CreateChannelLayoutStore`, `CreateMemberBlockStore`,
`CreateMemberProfileStore`, `CreateAttachmentStore`, `CreateReadMarkerStore`, `CreateNotificationMuteStore`,
`CreatePushTargetStore`, `CreateServerBanStore` and `CreateInviteStore`. A third-party driver written before one
of them existed still loads, and fails only when that store is used.

Some methods added to a store later work the same way:

- `ITextMessageStore`: `ReadHistoryAfterAsync` (a page going forward from a cursor, for
  [reading around a message](messages.md#reading-around-a-message-and-forwards)), `FindLatestAsync` (the newest
  message that is not deleted, optionally leaving out one author's, which is what unread is measured against),
  `PurgePlaintextAsync`, and `FindExpiredAsync` and `RemoveAsync` (for
  [disappearing messages](messages.md#disappearing-messages)) refuse by default.
- `IMessageReportStore`: `ListAsync`, `FindAsync`, `SetStatusAsync` and `CountAsync` refuse by default. The three
  for files, `AddAsync(report, files)`, `ListFilesAsync` and `EraseFileKeysAsync`, keep no files instead.

`RelationalDatabaseDriver` implements all of them, and `AddRaindropDatabase` registers the stores.

### Schema methods

- `EnsureSchemaAsync` creates the baseline schema. It must be safe to run on every startup, since it does run
  unless `DatabaseOptions.AutoCreateSchema` is turned off.
- `GetSchemaStatusAsync` and `MigrateSchemaAsync` are for [schema migrations](#schema-migrations).
- `ResetSchemaAsync` is for development only. It drops every table the driver owns, if present, so that a fresh
  `EnsureSchemaAsync` right after starts the server from an empty database. It runs before `EnsureSchemaAsync` when
  `DatabaseOptions.WipeOnStartup` is set (`database.wipeOnStartup` / `RAINDROP_DEV_WIPE_DATABASE`; see
  [Local development & Docker](local-development-and-docker.md#wiping-the-database-on-every-start)).

The default `ResetSchemaAsync` refuses, so a driver written before it existed still loads and fails only if a server
owner asks it to wipe. `RelationalDatabaseDriver` implements it once for all three shipped drivers: every engine
here accepts `DROP TABLE IF EXISTS` (SQL Server since 2016 SP1), so unlike `SchemaStatements` it needs no
per-dialect override.

## Discovery

[`DatabaseDriverRegistry`](../RaindropServer/Data/DatabaseDriverRegistry.cs) looks for drivers in three places and
caches the result after the first lookup:

1. Assemblies already loaded into the process.
2. Files named `RaindropServer.Data.*.dll` next to the executable.
3. Any `*.dll` in a `drivers/` folder next to the executable, subfolders included. This is how a third-party driver
   is added without touching this repository.

A driver class needs a constructor with no arguments. A driver is only used when the server owner names it in
[`database.provider`](configuration.md#database), so a SQLite server never opens the Postgres or SQL Server client
libraries.

`DatabaseDriverRegistry.Resolve(name)` looks the driver up, ignoring case. It throws if the name does not match
exactly one driver, listing the installed ones, or the assemblies that share the name.

## The relational store family

In practice a driver derives from
[`RelationalDatabaseDriver`](../RaindropServer/Data/Relational/RelationalDatabaseDriver.cs) and supplies:

- a `DbConnection` factory
- its SQL dialect, and the baseline DDL in that dialect
- how a timestamp is bound to a parameter, where the provider disagrees

Everything else is in the shared `Relational*Store` classes under
[`RaindropServer/Data/Relational/`](../RaindropServer/Data/Relational/). `RelationalStore.cs` holds the ADO.NET code
every store shares. The rest implement the `I*Store` interfaces, such as `RelationalUserStore.cs`,
`RelationalChannelStore.cs`, `RelationalRoleStore.cs` and `RelationalTextMessageStore.cs`. Newer ones follow the same
naming: `RelationalServerBanStore`, `RelationalInviteStore`, `RelationalMessagePinStore`, `RelationalChannelLayoutStore`,
`RelationalMemberProfileStore`, `RelationalIdentityReplacementStore`.

### The three shipped drivers

| Driver | Assembly | Connection string example |
|---|---|---|
| SQLite (default) | [`RaindropServer.Data.Sqlite`](../RaindropServer.Data.Sqlite/) | `Data Source=raindrop.db` |
| PostgreSQL | [`RaindropServer.Data.Postgres`](../RaindropServer.Data.Postgres/) | `Host=localhost;Port=5432;Database=raindrop;Username=raindrop;Password=…` |
| SQL Server | [`RaindropServer.Data.SqlServer`](../RaindropServer.Data.SqlServer/) | `Server=localhost,1433;Database=raindrop;User Id=raindrop;Password=…;TrustServerCertificate=True` |

Each is one file: `SqliteDatabaseDriver.cs`, `PostgresDatabaseDriver.cs`, `SqlServerDatabaseDriver.cs`.

### Shared SQL

The stores' SQL stays inside the subset all three databases understand: named `@parameters` and no
dialect-specific functions. UUIDs are stored as 36-character text, not native GUID columns, because SQLite,
PostgreSQL and SQL Server disagree on GUID typing and byte order.

Two things could not stay in that subset, and are asked of the driver: limiting rows and locking a row.

### Limiting rows

Message history needs a row limit. SQLite and PostgreSQL take `LIMIT`, SQL Server wants `OFFSET … FETCH`. The
stores ask through `ApplyRowLimit`, which `RaindropServer.Data.SqlServer` overrides and the other two inherit
unchanged.

### Locking a row that will be changed

A transaction that reads a row in order to change it has to lock the row. Under READ COMMITTED, the default on
PostgreSQL and SQL Server, a plain `SELECT` takes no lock, so two writers can both read the old row and the later
write wins even when it is older. Read markers moved backwards that way on those databases, before CI first ran the
store tests there.

Such a `SELECT` puts two strings from the driver into its SQL:

| Driver property | Where it goes | Value |
|---|---|---|
| `LockForUpdateTableHint` | Straight after the table name | SQL Server: `WITH (UPDLOCK, HOLDLOCK)`, which also holds the key range of a row that does not exist yet |
| `LockForUpdateSuffix` | At the end | PostgreSQL: `FOR UPDATE` |

SQLite needs neither: one writer at a time holds the whole file.

PostgreSQL cannot lock a row that is not there yet. A store that inserts when it found none therefore retries once
the duplicate key tells it another writer got there first (`RelationalReadMarkerStore.AdvanceAsync`).

On SQL Server the locked row must also be looked up with parameters of the key columns' own type (`varchar`,
`DbType.AnsiString`). An `nvarchar` parameter converts the column and locks a range of keys instead of one, and
racing writers deadlock.

### Binding byte arrays

Bind byte arrays with `AddBytes`, never `AddValue`. SqlClient sends an untyped null as `nvarchar`, which SQL Server
refuses to store in a `varbinary` column. SQLite and PostgreSQL accept it, so only SQL Server catches the mistake.
`AddBytes` types the parameter as binary even when it is null. Every E2EE store uses it, and the store tests run on
SQL Server to keep it that way.

## Adding a driver

1. Derive from `RelationalDatabaseDriver`.
2. Override `CreateConnection` and `SchemaStatements`. The base declares both `protected internal`; override them
   as `protected override`.
3. Override `Dialect`. Without it the [migrations](#third-party-drivers) cannot run.
4. Give it a unique `Name`.
5. Put the DDL for every [baseline table](#all-the-tables) in `SchemaStatements`. A driver that leaves one out fails
   the first time something needs it. The stores come from the base class, and the tables created by migrations come
   from the migrations.

## Schema

### All the tables

These are the baseline's, created by each driver's `SchemaStatements`:

| Tables | Hold |
|---|---|
| `raindrop_users` | Accounts |
| `raindrop_channels` | Channels |
| `raindrop_text_messages` | Plaintext messages |
| `raindrop_deleted_messages` | [The original text of deleted messages](#deleted-messages) |
| `raindrop_roles`, `raindrop_role_permissions`, `raindrop_member_roles`, `raindrop_permission_rollouts` | [Roles](#roles-and-permissions), what they grant, who holds them, and one-time rollouts |
| `raindrop_voice_mutes` | [Members muted in every call](#voice-mutes) |
| `raindrop_user_identities`, `raindrop_devices`, `raindrop_identity_vaults`, `raindrop_authenticators`, `raindrop_pending_recoveries` | [E2EE identities](e2ee.md#storage), devices, and devices waiting to be let in without an authenticator code |
| `raindrop_key_backups` | Nothing: [emptied and unused](#the-migrations-so-far) since migration 3 |
| `raindrop_mls_groups`, `raindrop_mls_commits`, `raindrop_mls_key_packages`, `raindrop_mls_welcomes` | The MLS delivery service |
| `raindrop_mls_commit_devices` | Which device submitted each commit |
| `raindrop_mls_group_resets` | Every reset of a channel's group to a new generation |
| `raindrop_mls_group_bans` | Devices and accounts kept out of a channel's group |
| `raindrop_encrypted_messages` | Encrypted messages, merged with `raindrop_text_messages` when history is read |
| `raindrop_message_reports` | Reported encrypted messages, with the text the reporter revealed |
| `raindrop_attachments` | [Records of encrypted files](#attachments) |
| `raindrop_read_markers`, `raindrop_notification_mutes`, `raindrop_push_targets` | [Notification state](#notifications) |

These come from [migrations](#the-migrations-so-far):

| Tables | Hold |
|---|---|
| `raindrop_server_bans` | [Kicks and bans](members.md#removing-members-kick-and-ban) |
| `raindrop_invites`, `raindrop_invite_uses` | [Invites](members.md#invites) and who joined with which |
| `raindrop_message_updates` | [Edits and reactions](messages.md#edits-reactions-and-replies) |
| `raindrop_message_pins` | [Pinned messages](messages.md#pinned-messages) |
| `raindrop_channel_categories` | [Categories](channels.md#order-categories-and-topics) |
| `raindrop_member_blocks` | Who has blocked whom ([direct messages](channels.md#direct-messages)) |
| `raindrop_member_profiles` | [Member profiles](members.md#profiles) |
| `raindrop_recovery_authorities`, `raindrop_displaced_authenticators` | What [replacing an identity](e2ee.md#replacing-the-identity) needs |
| `raindrop_report_files` | [Files of reported messages](messages.md#reporting-an-encrypted-message) |

The migration runner itself keeps `raindrop_schema_migrations`, [the ledger](#the-ledger).

### Roles and permissions

Permissions are stored by name, one row per role and permission in `raindrop_role_permissions` (`role_id`,
`permission`, both the primary key). A new permission therefore needs no schema change, and a name this build does
not know survives a save (see [Roles & permissions](roles-and-permissions.md#permissions)).

`raindrop_roles.permissions` is still a `bigint`, written with the bits this build knows, so an older build, which
reads only that column, keeps working after a downgrade. A role with no name rows is read from the `bigint`. That is
how roles written before the table existed carry over: there is no one-time copy, and they are written as names the
next time they are saved.

Known limitation: edits made while an older build was running are not carried back into the name rows after
upgrading again, because only a role with no name rows falls back to the `bigint`.

The position column of `raindrop_roles` is spelled `sort_order` rather than `position`, which is a reserved keyword
in PostgreSQL.

`raindrop_permission_rollouts(rollout_id PK, applied_at)` records which one-time
[permission rollouts](roles-and-permissions.md#permission-rollouts) this database has had.

### Voice mutes

`raindrop_voice_mutes(user_id PK, muted_by, muted_at)` holds members a moderator muted in every voice call. It is the
one piece of [voice](voice.md) state that survives a restart; who is in which call lives in memory.

### Deleted messages

`raindrop_deleted_messages` holds the original text of every deleted message
([the deleted-message archive](messages.md#the-deleted-message-archive)). `message_id` is its primary key, so a
message is archived at most once. The other columns are `channel_id`, `channel_name`, `author_id`, `content`,
`sent_at`, `deleted_at`, `deleted_by` and `reason`, with an index on `(channel_id, deleted_at)`. Nothing in the server
reads it: it is there for the owner to query.

### End-to-end encryption

These tables hold public keys and opaque blobs in byte columns (`BLOB`, `bytea`, `varbinary`), with epochs as
`bigint`.

The commit log's primary key, `(channel_id, epoch)`, is what refuses a second commit for an epoch.
`RelationalStore.InTransactionAsync` runs a commit's epoch bump and log insert in one transaction.

### Attachments

`raindrop_attachments` records the encrypted files added to messages. It holds only the records: the bytes live in an
`IAttachmentStorage`, a folder by default (see [Attachments](attachments.md)).

- Columns: `attachment_id` (PK), `channel_id`, `uploader_id`, `uploader_device_id`, `kind`, `extension`,
  `ciphertext_size` and `received_size` (`bigint`), `ciphertext_sha256` (bytes, bound with `AddBytes`), `state`,
  `message_id`, `created_at`, `completed_at`, `deleted_at`.
- `state` is `uploading`, `uploaded`, `attached` or `deleted`, kept as text so a later state needs no migration.
- Indexes: `message_id`, `channel_id`, `(state, created_at)` and `(uploader_id, state)`.

Every change of state is a conditional `UPDATE`, and claiming files for a message is one per file inside
`InTransactionAsync`, so a race between two messages settles in the database.

### Notifications

The three [notification](notifications.md) tables hold state per account. `NotificationCleanup` clears them when a
channel is deleted, a member leaves or a device is revoked.

- `raindrop_read_markers(user_id, channel_id, read_at, read_message_id, updated_at)`, primary key
  `(user_id, channel_id)`. `read_at` and `read_message_id` are the marker's position. The row with `channel_id` all
  zeros is the account's floor, and its `read_message_id` is null. The store's `AdvanceAsync` only moves a row
  forward.
- `raindrop_notification_mutes(user_id, scope_id, muted_until, updated_at)`, primary key `(user_id, scope_id)`.
  `scope_id` is a channel, or all zeros for the whole server. A null `muted_until` lasts until it is turned off.
- `raindrop_push_targets(user_id, device_id, platform, gateway_token, payload_key, tag, created_at)`, primary key
  `(user_id, device_id)`: one row per device. `platform` is text, and `payload_key` is a byte column bound with
  `AddBytes`.

### Design choices

There are no foreign keys anywhere in the schema, `raindrop_member_roles` included. A message keeps pointing at the
UUID of an erased author (see [Users](users.md)), and the application code, not the database, keeps rows consistent.
Deleting a role therefore deletes its assignment rows explicitly rather than relying on `ON DELETE CASCADE`.

Most of this was designed before there were migrations, when `EnsureSchemaAsync` could only create what was missing.
That is why features added in that time got tables of their own (the archive, rollouts, voice mutes, attachments,
notifications): an existing database gained them on the next start without an `ALTER`.

## Schema migrations

`EnsureSchemaAsync` is the baseline and is frozen. It only creates what is missing, and its statement lists
(`SchemaStatements` in each driver) must never be edited again. Every schema change from now on is a numbered
migration in [`RaindropServer/Data/Migrations/`](../RaindropServer/Data/Migrations).

### Adding a migration

1. Subclass `SchemaMigration` with a `Version`, a `Name`, and `Statements(SqlDialect)` returning the SQL for `Sqlite`,
   `Postgres` or `SqlServer`. `Transactional` is `true` by default; return `false` for a statement the engine will not
   run inside a transaction.
2. Append it to `SchemaMigrations.All`, the ordered list in code, numbered 1, 2, 3… with no gaps
   (`SchemaMigrations.Checked` enforces it).
3. If it creates a table, add that table to `RelationalDatabaseDriver.TableNames`, so a development wipe drops it.
   `MigrationTests.Every_table_a_migrated_database_holds_is_one_a_reset_drops` fails otherwise.

### The migrations so far

`SchemaMigrations.All` holds thirteen.

| Migration | Changes |
|---|---|
| `0001_server_bans` | Creates `raindrop_server_bans` |
| `0002_invites` | Creates `raindrop_invites` and `raindrop_invite_uses` |
| `0003_clear_legacy_credentials` | Empties what passwords and key backup left behind; cannot be reversed |
| `0004_message_updates` | Creates `raindrop_message_updates` |
| `0005_message_pins` | Creates `raindrop_message_pins` |
| `0006_channel_layout` | Adds three columns to `raindrop_channels`; creates `raindrop_channel_categories` |
| `0007_direct_messages` | Adds two columns to `raindrop_channels`; creates `raindrop_member_blocks` |
| `0008_member_profiles` | Creates `raindrop_member_profiles` |
| `0009_disappearing_messages` | Adds columns to three tables |
| `0010_report_status` | Adds four columns to `raindrop_message_reports` |
| `0011_identity_replacement` | Creates two tables; adds two columns to `raindrop_user_identities` |
| `0012_report_files` | Creates `raindrop_report_files` |
| `0013_erased_member_profiles` | Deletes the profiles of erased accounts; cannot be reversed |

In detail:

- `0001_server_bans`: `raindrop_server_bans(user_id PK, kind, until_at, reason, removed_by, removed_at)`, one row per
  removed account. `kind` is `kick` or `ban`, `until_at` is null for a ban, and `removed_by` is null when the owner
  removed them at the console or dashboard. Replacing a ban is one statement per account.
- `0002_invites`: `raindrop_invites(invite_id PK, code_hash unique, created_by, created_at, expires_at, max_uses,
  uses, revoked_at)`, where `code_hash` is the SHA-256 hex of the normalised code and the code itself is never stored,
  and `raindrop_invite_uses(invite_id, user_id PK, used_at)`, who joined with which invite. Spending an invite is one
  conditional `UPDATE … SET uses = uses + 1 WHERE <usable>`.
- `0003_clear_legacy_credentials` creates nothing. It sets every `raindrop_users.password_hash` to NULL and empties
  `raindrop_key_backups`, which the removed password calls and per-server key backup left behind. The column and the
  table stay, empty and unused, because the frozen baseline would create the table again on every start. It cannot be
  reversed: going back to an older build, which expects passwords and backups, needs a database backup taken before
  this one ran.
- `0004_message_updates`: `raindrop_message_updates(update_id PK, message_id, channel_id, author_id, device_id, epoch,
  ciphertext, sent_at)`, with indexes on `(message_id, sent_at)` and `(channel_id, sent_at, update_id)`. One row per
  edit or reaction, which the server cannot tell apart.
- `0005_message_pins`: `raindrop_message_pins(message_id PK, channel_id, pinned_by, pinned_at)`, with an index on
  `(channel_id, pinned_at)`. One row per pinned message.
- `0006_channel_layout` adds `sort_order` (default 0), `category_id` and `topic` to `raindrop_channels`, and creates
  `raindrop_channel_categories(category_id PK, name, sort_order, created_at)`.
- `0007_direct_messages` adds `direct_a` and `direct_b` (nullable user ids) to `raindrop_channels`, set only on a direct
  channel, and creates `raindrop_member_blocks(blocker_id, blocked_id, created_at)`, primary key
  `(blocker_id, blocked_id)`.
- `0008_member_profiles`: `raindrop_member_profiles(user_id PK, sealed_profile, updated_at)`, one row per member with a
  profile. The blob is sealed on the member's device.
- `0009_disappearing_messages` adds `disappear_after_seconds` (nullable) to `raindrop_channels`, and a nullable
  `expires_at` to `raindrop_encrypted_messages` and `raindrop_message_updates`, with an index on
  `raindrop_encrypted_messages(expires_at)` that the sweep reads.
- `0010_report_status` adds `status` (`NOT NULL DEFAULT 'open'`, so existing reports become open), `resolved_by`,
  `resolved_at` and `resolution_note` to `raindrop_message_reports`, with indexes on `(status, reported_at)` and
  `(reported_at)`.
- `0011_identity_replacement` creates `raindrop_recovery_authorities(user_id PK, lookup_id unique, public_key,
  sealed_key, created_at)` and `raindrop_displaced_authenticators(entry_id PK, user_id, secret NULL, backup_codes,
  last_step, created_at, displaced_at)`, with an index on `(user_id, displaced_at)`. A null `secret` records that the
  account had no authenticator. It adds `reset_at` (nullable) and `reset_reason` (`NOT NULL DEFAULT 0`) to
  `raindrop_user_identities`, so an identity reset before this migration reads as never reset. Replacing an identity
  writes across these and the identity, device, vault, authenticator and recovery-wait tables in one transaction
  (`RelationalIdentityReplacementStore.TrySwapAsync`).
- `0012_report_files`: `raindrop_report_files(report_id, position, attachment_id, kind, extension, ciphertext_size,
  ciphertext_sha256, file_key NULL)`, primary key `(report_id, position)`, with an index on `attachment_id`. One row per
  file of a reported message. A row with a `file_key` keeps the file from being removed.
- `0013_erased_member_profiles` creates nothing. It deletes the `raindrop_member_profiles` rows whose account is
  erased (`raindrop_users.status` 2). Earlier builds left one behind when a preserved account's retention ran out.
  The profiles of active, removed and left-but-preserved accounts stay. It cannot be reversed.

### The ledger

`raindrop_schema_migrations` (`version` primary key, `name`, `applied_at`) records what has been applied. No ledger
means version 0.

`MigrateSchemaAsync` creates the ledger if it is missing. It refuses a database whose ledger holds a version newer than
this build knows (`SchemaVersionException`), then applies each pending migration in its own transaction. The ledger row
is written first in that transaction, so a second server racing on the same database fails on the primary key before it
has run any statement. A failing migration is rolled back and reported as `Schema migration 000N_name failed and was
rolled back`. A non-transactional migration runs its statements and then records itself.

`GetSchemaStatusAsync` returns a `SchemaStatus` (`CurrentVersion`, `LatestVersion`, `Pending`, `IsNewerThanServer`).

### At startup

With `database.autoCreateSchema` on (the default), `InitializeRaindropDatabaseAsync` runs `EnsureSchemaAsync`, then
`MigrateSchemaAsync`, printing each migration applied, then seeds the roles.

With it off, the server only reads the status. It refuses to start if the database is newer than the build or has
pending migrations, pointing at `ServerCli migrate --script`. That command prints the pending SQL, with the ledger
inserts, for the configured database. It changes nothing, and exits 0, or 1 on a problem.

The console's `db` command also shows the schema version and the pending count.

### SQLite

`ALTER TABLE … ADD COLUMN` works. Changing or dropping a column needs a table rebuild: create the new table, copy,
drop the old one, rename, and create the indexes again. A helper for that will be written the first time a migration
needs it. `PRAGMA journal_mode` stays in the baseline, outside any transaction.

### Third-party drivers

A driver that is not relational can ignore all of this: `GetSchemaStatusAsync` and `MigrateSchemaAsync` do nothing by
default, so it still loads.

A relational driver that derives from `RelationalDatabaseDriver` overrides `Dialect`, as the three shipped drivers do.
It may override `MigrationLedgerStatement` and `MigrationStatements(migration)` to supply its own SQL, which it has to
do if its database speaks none of the three dialects. `Tables` exposes the table list.

### Tests

`MigrationTests` run on SQLite only, each on a private temp file, because the shared Postgres and SQL Server test
databases would record made-up versions.

The other store tests use `TestDatabases.OpenAsync`, which also runs `MigrateSchemaAsync`, so the real migrations run on
every database under test. It prepares the shared PostgreSQL and SQL Server databases once per run. Many tests start at
once, and a fresh database given the same `CREATE TABLE IF NOT EXISTS` from many connections at the same moment fails on
PostgreSQL's catalog and on SQL Server's index names.

## Related

- [Configuration](configuration.md#database): the `database` section and `RAINDROP_DB_*` environment variables.
- [Local development & Docker](local-development-and-docker.md): running Postgres or SQL Server locally with
  `docker-compose.yml`.
