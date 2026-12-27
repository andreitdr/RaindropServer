# Database modules

## The contract

[`IDatabaseDriver`](../RaindropServer/Data/IDatabaseDriver.cs) is the whole contract a database module
implements: a `Name`, a store per kind of data (`IUserStore`, `IChannelStore`, `IRoleStore`,
`ITextMessageStore`, `IDeletedMessageStore`, `IVoiceMuteStore`, `IAttachmentStore`, and for end-to-end
encryption `IDeviceStore`, and for [notifications](notifications.md) `IReadMarkerStore`,
`INotificationMuteStore` and `IPushTargetStore`), and idempotent baseline schema DDL (`EnsureSchemaAsync` — must be safe to run on every
startup, since it runs unless `DatabaseOptions.AutoCreateSchema` is turned off) and schema migrations
(`GetSchemaStatusAsync`, `MigrateSchemaAsync` — see [Schema migrations](#schema-migrations)).

`ResetSchemaAsync` is the dev-only counterpart: drops every table the driver owns, if present, so a
fresh `EnsureSchemaAsync` right after starts the server from an empty database. It runs before
`EnsureSchemaAsync` when `DatabaseOptions.WipeOnStartup` (`database.wipeOnStartup` /
`RAINDROP_DEV_WIPE_DATABASE`) is set — see
[Local development & Docker](local-development-and-docker.md#wiping-the-database-on-every-start). The
default implementation refuses, so a driver written before this existed still loads and only fails if
a server owner actually asks it to wipe; `RelationalDatabaseDriver` implements it once, generically,
for all three shipped drivers — `DROP TABLE IF EXISTS` is standard SQL every engine here accepts (SQL
Server since 2016 SP1), so unlike `SchemaStatements` it needs no per-dialect override.

## Discovery

[`DatabaseDriverRegistry`](../RaindropServer/Data/DatabaseDriverRegistry.cs) discovers drivers from
three places, cached after the first lookup:

1. Assemblies already loaded into the process.
2. Files named `RaindropServer.Data.*.dll` sitting next to the executable.
3. Any `*.dll` in a `drivers/` folder next to the executable — this is how a **third-party driver**
   gets added without touching this repository at all.

A driver is only ever *used* when the server owner names it in `database.provider` in configuration
(see [Configuration](configuration.md#database)) — so a SQLite server never even opens the Postgres or
SQL Server client libraries, because their assemblies are never loaded in the first place.
`DatabaseDriverRegistry.Resolve(name)` looks the driver up case-insensitively and throws, listing what
*is* installed, if the name doesn't match exactly one.

## The relational store family

In practice, a driver derives from
[`RelationalDatabaseDriver`](../RaindropServer/Data/Relational/RelationalDatabaseDriver.cs) and
supplies three things:

- a `DbConnection` factory,
- the DDL for its SQL dialect, and
- (where providers disagree) how a timestamp is bound to a parameter.

Everything else lives in the shared `Relational*Store` family under
[`RaindropServer/Data/Relational/`](../RaindropServer/Data/Relational/):

- `RelationalStore.cs` — the ADO.NET plumbing every store shares.
- `RelationalUserStore.cs`, `RelationalChannelStore.cs`, `RelationalRoleStore.cs`,
  `RelationalTextMessageStore.cs` — the `I*Store` implementations.

Their SQL stays inside the common subset all three supported databases understand: named `@parameters`,
no dialect-specific functions. **UUIDs are stored as 36-character text**, not native GUID columns,
because SQLite, PostgreSQL and SQL Server disagree on GUID typing and byte order.

The one statement that couldn't stay in that common subset is the row limit message history needs:
SQLite and PostgreSQL take `LIMIT`, SQL Server wants `OFFSET … FETCH`. It's asked of the driver
through `ApplyRowLimit`, which `RaindropServer.Data.SqlServer` overrides and the other two inherit
unchanged.

The other is locking a row that a transaction reads in order to change it. Under READ COMMITTED, the
default on PostgreSQL and SQL Server, a plain `SELECT` takes no lock, so two writers can both read the
old row and the later write wins even when it is older — which is how read markers moved backwards
there before CI first ran the store tests on those databases. A read-then-write `SELECT` puts the
driver's `LockForUpdateTableHint` straight after the table name (SQL Server: `WITH (UPDLOCK, HOLDLOCK)`,
which also holds the key range of a row that does not exist yet) and its `LockForUpdateSuffix` at the
end (PostgreSQL: `FOR UPDATE`). SQLite needs neither: one writer at a time holds the whole file. A row
that is not there yet cannot be locked on PostgreSQL, so a store that inserts when it found none retries
once the duplicate key tells it another writer got there first (`RelationalReadMarkerStore.AdvanceAsync`).

On SQL Server the locked row must also be looked up with parameters of the key columns' own type
(`varchar`, `DbType.AnsiString`): an `nvarchar` parameter converts the column, locks a range of keys
instead of one, and racing writers deadlock.

The store tests prepare the shared PostgreSQL and SQL Server test databases once per run
(`TestDatabases.OpenAsync`): many tests start at once, and a fresh database given the same
`CREATE TABLE IF NOT EXISTS` from many connections at the same moment fails on PostgreSQL's catalog and
on SQL Server's index names.

### The three shipped drivers

| Driver | Assembly | Connection string example |
|---|---|---|
| SQLite (default) | [`RaindropServer.Data.Sqlite`](../RaindropServer.Data.Sqlite/) | `Data Source=raindrop.db` |
| PostgreSQL | [`RaindropServer.Data.Postgres`](../RaindropServer.Data.Postgres/) | `Host=localhost;Port=5432;Database=raindrop;Username=raindrop;Password=…` |
| SQL Server | [`RaindropServer.Data.SqlServer`](../RaindropServer.Data.SqlServer/) | `Server=localhost,1433;Database=raindrop;User Id=raindrop;Password=…;TrustServerCertificate=True` |

Each is one file: `SqliteDatabaseDriver.cs`, `PostgresDatabaseDriver.cs`, `SqlServerDatabaseDriver.cs`.

## Adding a driver

1. Derive from `RelationalDatabaseDriver`.
2. Override `CreateConnection` and `SchemaStatements` — both are declared `protected internal` on the
   base and should be overridden as `protected override` in the derived driver.
3. Give it a unique `Name`.
4. Add the DDL for every table, including `raindrop_role_permissions` and `raindrop_deleted_messages` — a driver that leaves a table out
   will fail the first time something needs it. (A driver deriving from `RelationalDatabaseDriver` gets the
   store itself for free; it only supplies the per-dialect DDL.) `IDatabaseDriver` gained
   `CreateDeletedMessageStore` with the archive, so a third-party driver that implements the interface
   directly, rather than deriving from `RelationalDatabaseDriver`, has to add it.

## Schema

Tables: `raindrop_users`, `raindrop_channels`, `raindrop_text_messages`, `raindrop_roles`,
`raindrop_role_permissions`, `raindrop_member_roles`, `raindrop_deleted_messages`, `raindrop_permission_rollouts`,
`raindrop_voice_mutes`, and for [end-to-end encryption](e2ee.md#storage) `raindrop_user_identities`,
`raindrop_devices`, `raindrop_identity_vaults`, `raindrop_authenticators` and the delivery service's `raindrop_mls_groups`,
`raindrop_mls_commits`, `raindrop_mls_commit_devices` (which device submitted each commit),
`raindrop_mls_key_packages`, `raindrop_mls_welcomes`, `raindrop_mls_group_resets` (every reset of a channel's
group to a new generation) and `raindrop_mls_group_bans` (devices and accounts kept out of a channel's group), and
`raindrop_encrypted_messages` (encrypted messages, merged with `raindrop_text_messages` when history is
read), `raindrop_message_reports` (reported encrypted messages, with the text the reporter revealed) — public keys and opaque blobs in byte columns (`BLOB`, `bytea`, `varbinary`), epochs as `bigint` — and
`raindrop_attachments` ([attachments](attachments.md)), and for [notifications](notifications.md)
`raindrop_read_markers`, `raindrop_notification_mutes` and `raindrop_push_targets`, and, created by the first real
[migrations](#schema-migrations) rather than the baseline, `raindrop_server_bans` and `raindrop_invites` and
`raindrop_invite_uses` ([kick, ban and invites](members.md#removing-members-kick-and-ban)) and
`raindrop_message_updates` ([edits and reactions](messages.md#edits-reactions-and-replies)),
`raindrop_message_pins` ([pinned messages](messages.md#pinned-messages)), `raindrop_report_files`
([reported files](messages.md#reporting-an-encrypted-message)) and `raindrop_channel_categories`
([categories](channels.md#order-categories-and-topics); the same migration adds `sort_order`, `category_id` and
`topic` columns to `raindrop_channels`) and `raindrop_member_blocks` ([direct messages](channels.md#direct-messages);
the same migration adds `direct_a` and `direct_b` columns to `raindrop_channels`) and
`raindrop_member_profiles` ([member profiles](members.md#profiles)); [disappearing messages](messages.md#disappearing-messages)
add columns to existing tables (`disappear_after_seconds` on `raindrop_channels`, `expires_at` on
`raindrop_encrypted_messages` and `raindrop_message_updates`).

`CreateDeviceStore`, `CreateMlsGroupStore`, `CreateKeyPackageStore`,
`CreateWelcomeStore` and `CreateMessageReportStore` have **default interface implementations** that throw
`NotSupportedException` (as do `IMessageReportStore.CountAsync` and the other report methods added since, except
those for files, whose defaults keep none), so a third-party driver written before end-to-end encryption still loads; it
fails only when those stores are used. `RelationalDatabaseDriver` implements both, so a driver deriving
from it needs only their `CREATE TABLE` statements added to its DDL. The commit log's primary key
`(channel_id, epoch)` is load-bearing: it is what refuses a second commit for an epoch.
`RelationalStore.InTransactionAsync` runs the commit's epoch bump and log insert in one transaction.

**Bind byte arrays with `AddBytes`, never `AddValue`.** A null passed untyped is sent by SqlClient as
`nvarchar`, which SQL Server refuses to store in a `varbinary` column. SQLite and PostgreSQL accept it,
so only SQL Server catches the mistake. `AddBytes` types the parameter as binary even when it is null.
Every E2EE store uses it; the store tests run on SQL Server to keep it that way.

`raindrop_permission_rollouts(rollout_id PK, applied_at)` records which one-time
[permission rollouts](roles-and-permissions.md#permission-rollouts) this database has had.
`raindrop_voice_mutes(user_id PK, muted_by, muted_at)` holds members muted in every voice call by a
moderator — the one piece of [voice](voice.md) state that survives a restart (who is in which call lives
in memory). Both were added as new tables, so existing databases gain them without an `ALTER`. A
third-party driver deriving from `RelationalDatabaseDriver` gets the stores for free but has to add the
two `CREATE TABLE` statements to its own DDL.

`raindrop_attachments` records the encrypted files added to messages — **only the records**: the bytes
live in an `IAttachmentStorage` (a folder by default). Columns `attachment_id` (PK), `channel_id`,
`uploader_id`, `uploader_device_id`, `kind`, `extension`, `ciphertext_size` and `received_size`
(`bigint`), `ciphertext_sha256` (bytes, bound with `AddBytes`), `state` (`uploading`, `uploaded`,
`attached`, `deleted` — text, so a later state needs no migration), `message_id`, `created_at`,
`completed_at`, `deleted_at`; indexes on `message_id`, `channel_id`, `(state, created_at)` and
`(uploader_id, state)`. Every transition is a conditional `UPDATE`, and claiming files for a message is
one per file inside `InTransactionAsync`, so a race between two messages settles in the database.
`CreateAttachmentStore` has the same refusing default as the E2EE factories. A new table, so existing
databases gain it without an `ALTER`; a third-party driver deriving from `RelationalDatabaseDriver` adds
its `CREATE TABLE`.

The three [notification](notifications.md) tables hold state per account, and are cleaned up when a
channel is deleted, a member leaves or a device is revoked (`NotificationCleanup`):

- `raindrop_read_markers(user_id, channel_id, read_at, read_message_id, updated_at)`, primary key
  `(user_id, channel_id)`. `read_at` and `read_message_id` are the marker's position. The row with
  `channel_id` all zeros is the account's floor; `read_message_id` is null there. The store's
  `AdvanceAsync` only moves a row forward.
- `raindrop_notification_mutes(user_id, scope_id, muted_until, updated_at)`, primary key
  `(user_id, scope_id)`. `scope_id` is a channel, or all zeros for the whole server; a null
  `muted_until` is until it is turned off.
- `raindrop_push_targets(user_id, device_id, platform, gateway_token, payload_key, tag, created_at)`,
  primary key `(user_id, device_id)`: one row per device. `platform` is text, and `payload_key` is a
  byte column bound with `AddBytes`.

`IDatabaseDriver` gained `CreateReadMarkerStore`, `CreateNotificationMuteStore` and
`CreatePushTargetStore`, each with the same refusing default as the E2EE factories, so an older
third-party driver still loads and fails only when notifications are used. `ITextMessageStore` gained
two default methods that refuse the same way: `ReadHistoryAfterAsync` (a page going forward from a
cursor, for [reading around a message](messages.md#reading-around-a-message-and-forwards)) and
`FindLatestAsync` (the newest message that is not deleted, optionally leaving out one author's, which
is what unread is measured against). `RelationalDatabaseDriver` implements all of them; a driver
deriving from it adds the three `CREATE TABLE` statements. All three are new tables, so existing
databases gain them without an `ALTER`.

`raindrop_deleted_messages` holds the original text of every deleted message (see
[the deleted-message archive](messages.md#the-deleted-message-archive)): `message_id` is its primary key —
a message is archived at most once — beside `channel_id`, `channel_name`, `author_id`, `content`, `sent_at`,
`deleted_at`, `deleted_by` and `reason`, with an index on `(channel_id, deleted_at)`. It was added as a *new*
table, so an existing database gains it on the next start without an `ALTER`. Nothing in the server reads
it: it is there for the owner to query.

Notable design choices, most of them made before there were migrations, when `EnsureSchemaAsync`
could only create what's *missing* (see [Schema migrations](#schema-migrations) for what changing a
table looks like now):

- **Permissions are stored by name**, one row per role and permission in `raindrop_role_permissions`
  (`role_id`, `permission`, both the primary key), so a new permission needs no schema change and a
  name this build does not know survives a save (see
  [Roles & permissions](roles-and-permissions.md#permissions)). `raindrop_roles.permissions` is still
  a `bigint` and is still written with the bits this build knows, so an older build, which reads only
  that column, keeps working after a downgrade. A role with **no** name rows is read from the `bigint`:
  that is how roles written before the table existed carry over, lazily, and they are written as names
  the next time they are saved (there is no one-time copy). Known limitation: edits made while an older
  build was running are not carried back into the name rows after upgrading again, because only a role
  with no name rows falls back to the `bigint`.
- The role table's position column is spelled `sort_order` rather than `position`, because `position`
  is a reserved keyword in PostgreSQL.
- **There are no foreign keys anywhere in the schema**, `raindrop_member_roles` included. A message
  keeps pointing at the UUID of an erased author (see [Users](users.md)); the application code, not
  the database, is what keeps rows consistent. Consequently, deleting a role explicitly deletes its
  assignment rows too, rather than relying on `ON DELETE CASCADE`.

## Related

- [Configuration](configuration.md#database) — the `database` section and `RAINDROP_DB_*` environment
  variables.
- [Local development & Docker](local-development-and-docker.md) — running Postgres/SQL Server locally
  via `docker-compose.yml`.

## Schema migrations

`EnsureSchemaAsync` is the **baseline** and is frozen: it only creates what is missing, and its
statement lists (`SchemaStatements` in each driver) must never be edited again. Every schema change from
now on is a numbered migration in
[`RaindropServer/Data/Migrations/`](../RaindropServer/Data/Migrations).

**Adding one.** Subclass `SchemaMigration`: a `Version`, a `Name`, `Statements(SqlDialect)` returning the
SQL for `Sqlite`, `Postgres` or `SqlServer`, and optionally `Transactional` (default `true`; return
`false` for a statement the engine will not run inside a transaction). Append it to
`SchemaMigrations.All`, the ordered list in code, numbered 1, 2, 3… with no gaps (`SchemaMigrations.Checked`
enforces it). `All` holds `0001_server_bans`, `0002_invites`, `0003_clear_legacy_credentials`, `0004_message_updates`,
`0005_message_pins`, `0006_channel_layout`, `0007_direct_messages`, `0008_member_profiles`, `0009_disappearing_messages`, `0010_report_status`, `0011_identity_replacement`,
`0012_report_files` and `0013_erased_member_profiles` so far. A migration that creates a table must also have that table in
`RelationalDatabaseDriver.TableNames`, so a dev wipe drops it; `MigrationTests.Every_table_a_migrated_database_holds_is_one_a_reset_drops`
fails otherwise.

**The migrations so far.**

- `0001_server_bans` creates `raindrop_server_bans(user_id PK, kind, until_at, reason, removed_by, removed_at)`:
  one row per removed account, `kind` `kick` or `ban`, `until_at` null for a ban, `removed_by` null when the owner
  removed them at the console or dashboard.
- `0002_invites` creates `raindrop_invites(invite_id PK, code_hash unique, created_by, created_at, expires_at,
  max_uses, uses, revoked_at)` (`code_hash` is the SHA-256 hex of the normalised code; the code itself is never
  stored) and `raindrop_invite_uses(invite_id, user_id PK, used_at)`, who joined with which invite.
- `0003_clear_legacy_credentials` creates nothing. It sets every `raindrop_users.password_hash` to NULL and
  empties `raindrop_key_backups`, which the removed password calls and per-server key backup left behind. The
  column and the table stay, empty and unused, because the frozen baseline would create the table again on
  every start. **It cannot be reversed**: going back to an older build, which expects passwords and backups,
  needs a database backup taken before this one ran.
- `0004_message_updates` creates `raindrop_message_updates(update_id PK, message_id, channel_id, author_id,
  device_id, epoch, ciphertext, sent_at)`, with indexes on `(message_id, sent_at)` and
  `(channel_id, sent_at, update_id)`: one row per edit or reaction, which the server cannot tell apart.
- `0005_message_pins` creates `raindrop_message_pins(message_id PK, channel_id, pinned_by, pinned_at)`, with an
  index on `(channel_id, pinned_at)`: one row per pinned message.
- `0006_channel_layout` adds `sort_order` (default 0), `category_id` and `topic` to `raindrop_channels`, and
  creates `raindrop_channel_categories(category_id PK, name, sort_order, created_at)`.
- `0007_direct_messages` adds `direct_a` and `direct_b` (nullable user ids) to `raindrop_channels`, set only on
  a direct channel, and creates `raindrop_member_blocks(blocker_id, blocked_id PK, created_at)`.
- `0008_member_profiles` creates `raindrop_member_profiles(user_id PK, sealed_profile, updated_at)`: one row per
  member with a profile, the blob being sealed on the member's device.
- `0009_disappearing_messages` adds `disappear_after_seconds` (nullable) to `raindrop_channels`, and a nullable
  `expires_at` to `raindrop_encrypted_messages` and to `raindrop_message_updates`, with an index on
  `raindrop_encrypted_messages(expires_at)` that the sweep reads.
- `0010_report_status` adds `status` (`NOT NULL DEFAULT 'open'`, so existing reports become open), `resolved_by`,
  `resolved_at` and `resolution_note` to `raindrop_message_reports`, with indexes on `(status, reported_at)` and
  `(reported_at)`.
- `0011_identity_replacement` creates `raindrop_recovery_authorities(user_id PK, lookup_id unique, public_key,
  sealed_key, created_at)` and `raindrop_displaced_authenticators(entry_id PK, user_id, secret NULL,
  backup_codes, last_step, created_at, displaced_at)` with an index on `(user_id, displaced_at)` (a null
  `secret` records that the account had no authenticator), and adds `reset_at` (nullable) and `reset_reason`
  (`NOT NULL DEFAULT 0`) to `raindrop_user_identities`, so an identity reset before it reads as never reset.
  Replacing an identity writes across these, the identity, device, vault, authenticator and recovery-wait
  tables in one transaction (`RelationalIdentityReplacementStore.TrySwapAsync`).
- `0012_report_files` creates `raindrop_report_files(report_id, position, attachment_id, kind, extension,
  ciphertext_size, ciphertext_sha256, file_key NULL)`, primary key `(report_id, position)`, with an index on
  `attachment_id`: one row per file of a reported message. A row with a `file_key` keeps the file from being
  removed. `IMessageReportStore` gained `AddAsync(report, files)`, `ListFilesAsync` and `EraseFileKeysAsync`,
  with defaults that keep no files, so an older driver still loads.
- `0013_erased_member_profiles` creates nothing. It deletes the `raindrop_member_profiles` rows whose account is
  erased (`raindrop_users.status` 2), which earlier builds left behind when a preserved account's retention ran out.
  The profiles of active, removed and left-but-preserved accounts stay. It cannot be reversed.

`IDatabaseDriver` also gained `CreateIdentityReplacementStore` (`IIdentityReplacementStore`,
`RelationalIdentityReplacementStore`; the same refusing default), and `CreateMemberProfileStore` (`IMemberProfileStore`, `RelationalMemberProfileStore`), with the
same refusing default, and `CreateMessagePinStore` and `CreateChannelLayoutStore` (`IMessagePinStore`,
`IChannelLayoutStore`; `RelationalMessagePinStore`, `RelationalChannelLayoutStore`). It gained `CreateServerBanStore`, `CreateInviteStore` and `CreateMessageUpdateStore` (`IServerBanStore`, `IInviteStore`, `IMessageUpdateStore`), with
the same refusing defaults as `CreateDeviceStore`, so an older third-party driver loads and fails only when
moderation or message updates are used. `RelationalDatabaseDriver` implements them (`RelationalServerBanStore`,
`RelationalInviteStore`) and `AddRaindropDatabase` registers them; a driver deriving from it needs nothing more,
as the statements come from the migrations. Spending an invite is one conditional
`UPDATE … SET uses = uses + 1 WHERE <usable>`, and replacing a ban is one statement per account.

**The ledger.** `raindrop_schema_migrations` (`version` primary key, `name`, `applied_at`) records what
has been applied; no ledger means version 0. `MigrateSchemaAsync` creates it if missing, refuses a database
whose ledger holds a version newer than this build knows (`SchemaVersionException`), then applies each
pending migration in its own transaction. The ledger row is written **first** in that transaction, so a
second server racing on the same database fails on the primary key before running any statement. A
failing migration is rolled back and reported as `Schema migration 000N_name failed and was rolled
back`. A non-transactional migration runs its statements and then records itself. `GetSchemaStatusAsync`
returns a `SchemaStatus` (`CurrentVersion`, `LatestVersion`, `Pending`, `IsNewerThanServer`).

**At startup.** With `database.autoCreateSchema` on (the default), `InitializeRaindropDatabaseAsync`
runs `EnsureSchemaAsync`, then `MigrateSchemaAsync` (logging each migration applied), then seeds the
roles. With it off the server only reads the status and refuses to start if the database is newer than
the build or has pending migrations, pointing at `ServerCli migrate --script`, which prints the pending
SQL (with the ledger inserts) for the configured database, changes nothing, and exits 0, or 1 on a problem.
The console `db` command also shows the schema version and the pending count.

**SQLite.** `ALTER TABLE … ADD COLUMN` works. Changing or dropping a column needs the table-rebuild
pattern (create the new table, copy, drop the old, rename, recreate the indexes); a helper will be written
the first time a migration needs it. `PRAGMA journal_mode` stays in the baseline, outside any transaction.

**Third-party drivers.** A non-relational driver can ignore all of this: `GetSchemaStatusAsync` and
`MigrateSchemaAsync` default to doing nothing, so it still loads. A relational driver that derives from
`RelationalDatabaseDriver` overrides `Dialect` (the three shipped drivers do) and may override
`MigrationLedgerStatement` and `MigrationStatements(migration)` to supply its own SQL. `Tables` exposes
the table list.

**Tests.** `MigrationTests` run on SQLite only, each on a private temp file, because the shared Postgres
and SQL Server test databases would record made-up versions. `TestDatabases.OpenAsync` also runs
`MigrateSchemaAsync`, so the real migrations run on every database under test.
