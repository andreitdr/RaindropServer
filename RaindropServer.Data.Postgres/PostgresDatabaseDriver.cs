using System.Data.Common;
using Npgsql;
using RaindropServer.Data.Migrations;
using RaindropServer.Data.Relational;

namespace RaindropServer.Data.Postgres;

/// <summary>
/// The PostgreSQL database module — enabled with <c>"provider": "postgres"</c>. The usual choice for
/// a server that expects real traffic or already has a Postgres instance to point at.
/// </summary>
/// <remarks>
/// Example connection string:
/// <c>Host=localhost;Port=5432;Database=raindrop;Username=raindrop;Password=…</c>.
/// </remarks>
public sealed class PostgresDatabaseDriver : RelationalDatabaseDriver
{
    public override string Name => "postgres";

    protected override SqlDialect? Dialect => SqlDialect.Postgres;

    protected override DbConnection CreateConnection(string connectionString) =>
        new NpgsqlConnection(connectionString);

    /// <summary>
    /// The columns are <c>timestamptz</c>, and Npgsql insists that a value bound to one be marked as
    /// UTC — the opposite of the timezone-less defaults the other drivers use.
    /// </summary>
    protected override void BindTimestamp(DbParameter parameter, DateTime utc) =>
        parameter.Value = DateTime.SpecifyKind(utc, DateTimeKind.Utc);

    /// <summary>Under READ COMMITTED a plain read takes no lock; this makes a second writer wait.</summary>
    protected override string LockForUpdateSuffix => " FOR UPDATE";

    /// <summary>
    /// The baseline schema: frozen. Change the schema with a new migration in
    /// <see cref="SchemaMigrations.All"/> instead of editing these statements.
    /// </summary>
    protected override IReadOnlyList<string> SchemaStatements =>
    [
        """
        CREATE TABLE IF NOT EXISTS raindrop_users (
            user_id             varchar(36)  NOT NULL PRIMARY KEY,
            username            varchar(32)  NULL,
            username_normalized varchar(32)  NULL,
            password_hash       varchar(256) NULL,
            status              integer      NOT NULL,
            created_at          timestamptz  NOT NULL,
            last_login_at       timestamptz  NULL,
            left_at             timestamptz  NULL,
            data_expires_at     timestamptz  NULL
        )
        """,

        // PostgreSQL treats NULLs as distinct in a unique index, so the erased accounts — which give
        // up their username but keep their UUID row — coexist here without extra ceremony.
        """
        CREATE UNIQUE INDEX IF NOT EXISTS ux_raindrop_users_username
            ON raindrop_users (username_normalized)
        """,

        """
        CREATE TABLE IF NOT EXISTS raindrop_channels (
            channel_id      varchar(36) NOT NULL PRIMARY KEY,
            channel_type    integer     NOT NULL,
            name            varchar(64) NOT NULL,
            name_normalized varchar(64) NOT NULL,
            created_by      varchar(36) NOT NULL,
            created_at      timestamptz NOT NULL
        )
        """,

        // Channel names are unique per server, so "#general" means one place to everybody here.
        """
        CREATE UNIQUE INDEX IF NOT EXISTS ux_raindrop_channels_name
            ON raindrop_channels (name_normalized)
        """,

        """
        CREATE TABLE IF NOT EXISTS raindrop_roles (
            role_id         varchar(36) NOT NULL PRIMARY KEY,
            name            varchar(64) NOT NULL,
            name_normalized varchar(64) NOT NULL,
            permissions     bigint      NOT NULL,
            sort_order      integer     NOT NULL,
            kind            integer     NOT NULL,
            created_at      timestamptz NOT NULL
        )
        """,

        // Role names are unique per server, so "give them Moderator" means one thing to everybody.
        """
        CREATE UNIQUE INDEX IF NOT EXISTS ux_raindrop_roles_name
            ON raindrop_roles (name_normalized)
        """,

        """
        CREATE TABLE IF NOT EXISTS raindrop_member_roles (
            user_id     varchar(36) NOT NULL,
            role_id     varchar(36) NOT NULL,
            assigned_at timestamptz NOT NULL,
            assigned_by varchar(36) NULL,
            PRIMARY KEY (user_id, role_id)
        )
        """,

        // The primary key already answers "what does this member hold"; this is the other direction,
        // which every permission change needs in order to find who was affected.
        """
        CREATE INDEX IF NOT EXISTS ix_raindrop_member_roles_role
            ON raindrop_member_roles (role_id)
        """,

        """
        CREATE TABLE IF NOT EXISTS raindrop_text_messages (
            message_id varchar(36) NOT NULL PRIMARY KEY,
            channel_id varchar(36) NOT NULL,
            author_id  varchar(36) NOT NULL,
            content    text        NULL,
            sent_at    timestamptz NOT NULL,
            deleted_at timestamptz NULL,
            deleted_by varchar(36) NULL
        )
        """,

        // The one query that matters: a channel's history, newest first. The columns are in the order
        // the paging cursor compares them, so a page is a range scan rather than a sort.
        """
        CREATE INDEX IF NOT EXISTS ix_raindrop_text_messages_history
            ON raindrop_text_messages (channel_id, sent_at, message_id)
        """,

        // The original text of deleted messages, kept for the server owner. No foreign keys, like
        // everything else here: the channel it names may well have been deleted.
        """
        CREATE TABLE IF NOT EXISTS raindrop_deleted_messages (
            message_id   varchar(36)  NOT NULL PRIMARY KEY,
            channel_id   varchar(36)  NOT NULL,
            channel_name varchar(256) NOT NULL,
            author_id    varchar(36)  NOT NULL,
            content      text         NOT NULL,
            sent_at      timestamptz  NOT NULL,
            deleted_at   timestamptz  NOT NULL,
            deleted_by   varchar(36)  NOT NULL,
            reason       varchar(64)  NOT NULL
        )
        """,

        """
        CREATE INDEX IF NOT EXISTS ix_raindrop_deleted_messages_channel
            ON raindrop_deleted_messages (channel_id, deleted_at)
        """,

        // Which one-time permission rollouts this database has had — see PermissionRollouts. A row
        // per rollout, so a permission added by a later build reaches the everyone role exactly once.
        """
        CREATE TABLE IF NOT EXISTS raindrop_permission_rollouts (
            rollout_id varchar(64) NOT NULL PRIMARY KEY,
            applied_at timestamptz NOT NULL
        )
        """,

        // The permissions each role grants, by name — so a permission this build does not know,
        // written by a newer or modified one, is kept rather than misread or erased. The flags column
        // on raindrop_roles is still written for older builds; this is what is read.
        """
        CREATE TABLE IF NOT EXISTS raindrop_role_permissions (
            role_id    varchar(36) NOT NULL,
            permission varchar(64) NOT NULL,
            PRIMARY KEY (role_id, permission)
        )
        """,

        // Members muted in every voice call by a moderator ("mute for everyone"). One row per muted
        // member; lifting the mute deletes it.
        """
        CREATE TABLE IF NOT EXISTS raindrop_voice_mutes (
            user_id  varchar(36) NOT NULL PRIMARY KEY,
            muted_by varchar(36) NOT NULL,
            muted_at timestamptz NOT NULL
        )
        """,

        // End-to-end encryption: users' public identity keys, their devices, and sealed key backups.
        """
        CREATE TABLE IF NOT EXISTS raindrop_user_identities (
            user_id      varchar(36) NOT NULL PRIMARY KEY,
            identity_key bytea       NOT NULL,
            updated_at   timestamptz NOT NULL
        )
        """,

        """
        CREATE TABLE IF NOT EXISTS raindrop_devices (
            user_id       varchar(36) NOT NULL,
            device_id     varchar(36) NOT NULL,
            signature_key bytea       NOT NULL,
            certificate   bytea       NOT NULL,
            created_at    timestamptz NOT NULL,
            revoked_at    timestamptz NULL,
            PRIMARY KEY (user_id, device_id)
        )
        """,

        """
        CREATE TABLE IF NOT EXISTS raindrop_key_backups (
            user_id    varchar(36) NOT NULL PRIMARY KEY,
            blob_data  bytea       NOT NULL,
            updated_at timestamptz NOT NULL
        )
        """,

        """
        CREATE TABLE IF NOT EXISTS raindrop_identity_vaults (
            user_id     varchar(36) NOT NULL PRIMARY KEY,
            lookup_id   varchar(64) NOT NULL,
            sealed_root bytea       NOT NULL,
            vault       bytea       NOT NULL,
            updated_at  timestamptz NOT NULL
        )
        """,

        """
        CREATE UNIQUE INDEX IF NOT EXISTS ux_raindrop_identity_vaults_lookup
            ON raindrop_identity_vaults (lookup_id)
        """,

        """
        CREATE TABLE IF NOT EXISTS raindrop_authenticators (
            user_id      varchar(36) NOT NULL PRIMARY KEY,
            secret       bytea       NOT NULL,
            backup_codes text        NOT NULL,
            last_step    bigint      NOT NULL,
            created_at   timestamptz NOT NULL
        )
        """,

        // Devices waiting to be let in without an authenticator code, one row per device.
        """
        CREATE TABLE IF NOT EXISTS raindrop_pending_recoveries (
            user_id       varchar(36) NOT NULL,
            device_id     varchar(36) NOT NULL,
            signature_key bytea       NOT NULL,
            requested_at  timestamptz NOT NULL,
            eligible_at   timestamptz NOT NULL,
            cancelled_at  timestamptz NULL,
            PRIMARY KEY (user_id, device_id)
        )
        """,

        // The MLS delivery service: groups, commit logs, key packages and pending Welcomes.
        """
        CREATE TABLE IF NOT EXISTS raindrop_mls_groups (
            channel_id       varchar(36) NOT NULL PRIMARY KEY,
            epoch            bigint      NOT NULL,
            group_info       bytea       NULL,
            group_info_epoch bigint      NOT NULL,
            updated_at       timestamptz NOT NULL
        )
        """,

        """
        CREATE TABLE IF NOT EXISTS raindrop_mls_commits (
            channel_id     varchar(36) NOT NULL,
            epoch          bigint      NOT NULL,
            message        bytea       NOT NULL,
            sender_user_id varchar(36) NOT NULL,
            created_at     timestamptz NOT NULL,
            PRIMARY KEY (channel_id, epoch)
        )
        """,

        """
        CREATE TABLE IF NOT EXISTS raindrop_mls_key_packages (
            package_id  varchar(36) NOT NULL PRIMARY KEY,
            user_id     varchar(36) NOT NULL,
            device_id   varchar(36) NOT NULL,
            key_package bytea       NOT NULL,
            last_resort integer     NOT NULL,
            created_at  timestamptz NOT NULL
        )
        """,

        """
        CREATE INDEX IF NOT EXISTS ix_raindrop_mls_key_packages_device
            ON raindrop_mls_key_packages (user_id, device_id, last_resort, created_at)
        """,

        """
        CREATE TABLE IF NOT EXISTS raindrop_mls_welcomes (
            welcome_id varchar(36) NOT NULL PRIMARY KEY,
            user_id    varchar(36) NOT NULL,
            device_id  varchar(36) NOT NULL,
            channel_id varchar(36) NOT NULL,
            epoch      bigint      NOT NULL,
            welcome    bytea       NOT NULL,
            created_at timestamptz NOT NULL
        )
        """,

        """
        CREATE INDEX IF NOT EXISTS ix_raindrop_mls_welcomes_device
            ON raindrop_mls_welcomes (user_id, device_id)
        """,

        // Group recovery: which device submitted each commit (a new table, so the commit log needs no
        // ALTER), every reset of a channel's group to a new generation (the key refuses a second
        // reset to the same generation, as the commit log's refuses a second commit for an epoch), and
        // the devices or accounts a channel's managers keep out of its group.
        """
        CREATE TABLE IF NOT EXISTS raindrop_mls_commit_devices (
            channel_id varchar(36) NOT NULL,
            epoch      bigint      NOT NULL,
            device_id  varchar(36) NOT NULL,
            PRIMARY KEY (channel_id, epoch)
        )
        """,

        """
        CREATE TABLE IF NOT EXISTS raindrop_mls_group_resets (
            channel_id             varchar(36) NOT NULL,
            generation             bigint      NOT NULL,
            reset_at               timestamptz NOT NULL,
            requested_by_user_id   varchar(36) NOT NULL,
            requested_by_device_id varchar(36) NOT NULL,
            reported_kind          varchar(32) NULL,
            reported_epoch         bigint      NULL,
            reported_sha256        bytea       NULL,
            sender_user_id         varchar(36) NULL,
            sender_device_id       varchar(36) NULL,
            PRIMARY KEY (channel_id, generation)
        )
        """,

        """
        CREATE TABLE IF NOT EXISTS raindrop_mls_group_bans (
            channel_id varchar(36) NOT NULL,
            user_id    varchar(36) NOT NULL,
            device_id  varchar(36) NOT NULL,
            banned_by  varchar(36) NOT NULL,
            banned_at  timestamptz NOT NULL,
            PRIMARY KEY (channel_id, user_id, device_id)
        )
        """,

        // End-to-end encrypted messages: MLS ciphertext the server cannot read.
        """
        CREATE TABLE IF NOT EXISTS raindrop_encrypted_messages (
            message_id varchar(36) NOT NULL PRIMARY KEY,
            channel_id varchar(36) NOT NULL,
            author_id  varchar(36) NOT NULL,
            device_id  varchar(36) NULL,
            epoch      bigint      NOT NULL,
            ciphertext bytea       NULL,
            sent_at    timestamptz NOT NULL,
            deleted_at timestamptz NULL,
            deleted_by varchar(36) NULL
        )
        """,

        """
        CREATE INDEX IF NOT EXISTS ix_raindrop_encrypted_messages_history
            ON raindrop_encrypted_messages (channel_id, sent_at, message_id)
        """,

        // Reported messages: the text of an encrypted message a member chose to reveal.
        """
        CREATE TABLE IF NOT EXISTS raindrop_message_reports (
            report_id   varchar(36) NOT NULL PRIMARY KEY,
            message_id  varchar(36) NOT NULL,
            channel_id  varchar(36) NOT NULL,
            author_id   varchar(36) NOT NULL,
            device_id   varchar(36) NOT NULL,
            reporter_id varchar(36) NOT NULL,
            body        text        NOT NULL,
            reason      text        NULL,
            sent_at     timestamptz NOT NULL,
            reported_at timestamptz NOT NULL
        )
        """,

        """
        CREATE INDEX IF NOT EXISTS ix_raindrop_message_reports_channel
            ON raindrop_message_reports (channel_id, reported_at)
        """,

        // Attachments: encrypted files added to messages. The server holds ciphertext and knows only
        // who uploaded it, for which channel, its declared extension and size, and which message
        // carries it; the bytes live in the attachment storage, not here.
        """
        CREATE TABLE IF NOT EXISTS raindrop_attachments (
            attachment_id      varchar(36) NOT NULL PRIMARY KEY,
            channel_id         varchar(36) NOT NULL,
            uploader_id        varchar(36) NOT NULL,
            uploader_device_id varchar(36) NOT NULL,
            kind               varchar(32) NOT NULL,
            extension          varchar(16) NOT NULL,
            ciphertext_size    bigint      NOT NULL,
            received_size      bigint      NOT NULL,
            ciphertext_sha256  bytea       NULL,
            state              varchar(16) NOT NULL,
            message_id         varchar(36) NULL,
            created_at         timestamptz NOT NULL,
            completed_at       timestamptz NULL,
            deleted_at         timestamptz NULL
        )
        """,
        """
        CREATE INDEX IF NOT EXISTS ix_raindrop_attachments_message
            ON raindrop_attachments (message_id)
        """,

        """
        CREATE INDEX IF NOT EXISTS ix_raindrop_attachments_channel
            ON raindrop_attachments (channel_id)
        """,

        """
        CREATE INDEX IF NOT EXISTS ix_raindrop_attachments_state
            ON raindrop_attachments (state, created_at)
        """,

        """
        CREATE INDEX IF NOT EXISTS ix_raindrop_attachments_uploader
            ON raindrop_attachments (uploader_id, state)
        """,

        // Notifications: each account's read markers (channel_id all zeros is the account's floor),
        // its mutes (scope_id all zeros is the whole server) and its devices' push targets.
        """
        CREATE TABLE IF NOT EXISTS raindrop_read_markers (
            user_id         varchar(36) NOT NULL,
            channel_id      varchar(36) NOT NULL,
            read_at         timestamptz NOT NULL,
            read_message_id varchar(36) NULL,
            updated_at      timestamptz NOT NULL,
            PRIMARY KEY (user_id, channel_id)
        )
        """,

        """
        CREATE TABLE IF NOT EXISTS raindrop_notification_mutes (
            user_id     varchar(36) NOT NULL,
            scope_id    varchar(36) NOT NULL,
            muted_until timestamptz NULL,
            updated_at  timestamptz NOT NULL,
            PRIMARY KEY (user_id, scope_id)
        )
        """,

        """
        CREATE TABLE IF NOT EXISTS raindrop_push_targets (
            user_id       varchar(36) NOT NULL,
            device_id     varchar(36) NOT NULL,
            platform      varchar(64) NOT NULL,
            gateway_token text NOT NULL,
            payload_key   bytea NOT NULL,
            tag           varchar(64) NOT NULL,
            created_at    timestamptz NOT NULL,
            PRIMARY KEY (user_id, device_id)
        )
        """
    ];
}
