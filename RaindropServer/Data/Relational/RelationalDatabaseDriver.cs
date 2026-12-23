using System.Data;
using System.Data.Common;
using RaindropServer.Attachments;
using RaindropServer.Channels;
using RaindropServer.Channels.Text;
using RaindropServer.Channels.Voice;
using RaindropServer.E2ee;
using RaindropServer.Members;
using RaindropServer.Notifications;
using RaindropServer.Roles;
using RaindropServer.Users;

namespace RaindropServer.Data.Relational;

/// <summary>
/// The base class real drivers derive from. Every SQL database Raindrop supports runs the same
/// queries — see <see cref="RelationalUserStore"/> — so a driver only has to supply a connection,
/// the DDL for its dialect, and, where it differs, how a timestamp is bound to a parameter.
/// </summary>
public abstract partial class RelationalDatabaseDriver : IDatabaseDriver
{
    /// <inheritdoc />
    public abstract string Name { get; }

    /// <summary>Opens a connection object (not yet opened) for this database.</summary>
    protected internal abstract DbConnection CreateConnection(string connectionString);

    /// <summary>
    /// The idempotent DDL for this dialect, one statement per entry. Statements run in order on every
    /// startup, so each must tolerate the objects already existing.
    /// </summary>
    protected internal abstract IReadOnlyList<string> SchemaStatements { get; }

    /// <summary>
    /// Binds a UTC timestamp to a parameter. The default drops the UTC marker, which is what a
    /// timezone-less column type expects; a driver whose column carries a timezone overrides this.
    /// All timestamps in the schema are UTC regardless.
    /// </summary>
    protected internal virtual void BindTimestamp(DbParameter parameter, DateTime utc)
        => parameter.Value = DateTime.SpecifyKind(utc, DateTimeKind.Unspecified);

    /// <summary>Reads a timestamp back as UTC, whatever kind the provider hands over.</summary>
    protected internal virtual DateTime ReadTimestamp(DbDataReader reader, int ordinal)
    {
        var value = reader.GetDateTime(ordinal);

        return value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };
    }

    /// <summary>
    /// Appends a row limit to a query that already has an <c>ORDER BY</c>. The one piece of SQL the
    /// three engines do not agree on: SQLite and PostgreSQL take <c>LIMIT</c>, SQL Server wants the
    /// standard <c>OFFSET … FETCH</c>, so it overrides this.
    /// </summary>
    /// <param name="orderedSql">The query to limit, ordered — an unordered limit returns arbitrary rows.</param>
    /// <param name="parameterName">The name of the parameter carrying the row count, e.g. "@limit".</param>
    protected internal virtual string ApplyRowLimit(string orderedSql, string parameterName) =>
        $"{orderedSql} LIMIT {parameterName}";

    /// <summary>
    /// Written straight after the table name in a <c>SELECT</c> that reads a row it is about to change,
    /// inside a transaction, so a second writer waits for the first instead of reading a stale row. Empty
    /// by default; SQL Server takes <c>WITH (UPDLOCK, HOLDLOCK)</c>, which also holds the key range of a
    /// row that is not there yet.
    /// </summary>
    protected internal virtual string LockForUpdateTableHint => string.Empty;

    /// <summary>
    /// Appended to the same <c>SELECT</c>: PostgreSQL's <c>FOR UPDATE</c>. Empty by default — SQLite lets
    /// one writer at a time into the whole file, so it needs neither.
    /// </summary>
    protected internal virtual string LockForUpdateSuffix => string.Empty;

    /// <inheritdoc />
    public IUserStore CreateUserStore(DatabaseOptions options) => new RelationalUserStore(this, options.ConnectionString);

    /// <inheritdoc />
    public IChannelStore CreateChannelStore(DatabaseOptions options) => new RelationalChannelStore(this, options.ConnectionString);

    /// <inheritdoc />
    public IRoleStore CreateRoleStore(DatabaseOptions options) => new RelationalRoleStore(this, options.ConnectionString);

    /// <inheritdoc />
    public ITextMessageStore CreateTextMessageStore(DatabaseOptions options) =>
        new RelationalTextMessageStore(this, options.ConnectionString);

    /// <inheritdoc />
    public IDeletedMessageStore CreateDeletedMessageStore(DatabaseOptions options) =>
        new RelationalDeletedMessageStore(this, options.ConnectionString);

    /// <inheritdoc />
    public IVoiceMuteStore CreateVoiceMuteStore(DatabaseOptions options) =>
        new RelationalVoiceMuteStore(this, options.ConnectionString);

    /// <inheritdoc />
    public IDeviceStore CreateDeviceStore(DatabaseOptions options) =>
        new RelationalDeviceStore(this, options.ConnectionString);

    /// <inheritdoc />
    public IIdentityVaultStore CreateIdentityVaultStore(DatabaseOptions options) =>
        new RelationalIdentityVaultStore(this, options.ConnectionString);

    /// <inheritdoc />
    public IAuthenticatorStore CreateAuthenticatorStore(DatabaseOptions options) =>
        new RelationalAuthenticatorStore(this, options.ConnectionString);

    /// <inheritdoc />
    public IRecoveryStore CreateRecoveryStore(DatabaseOptions options) =>
        new RelationalRecoveryStore(this, options.ConnectionString);

    /// <inheritdoc />
    public IIdentityReplacementStore CreateIdentityReplacementStore(DatabaseOptions options) =>
        new RelationalIdentityReplacementStore(this, options.ConnectionString);

    /// <inheritdoc />
    public IMlsGroupStore CreateMlsGroupStore(DatabaseOptions options) =>
        new RelationalMlsGroupStore(this, options.ConnectionString);

    /// <inheritdoc />
    public IKeyPackageStore CreateKeyPackageStore(DatabaseOptions options) =>
        new RelationalKeyPackageStore(this, options.ConnectionString);

    /// <inheritdoc />
    public IWelcomeStore CreateWelcomeStore(DatabaseOptions options) =>
        new RelationalWelcomeStore(this, options.ConnectionString);

    /// <inheritdoc />
    public IMessageReportStore CreateMessageReportStore(DatabaseOptions options) =>
        new RelationalMessageReportStore(this, options.ConnectionString);

    /// <inheritdoc />
    public IMessageUpdateStore CreateMessageUpdateStore(DatabaseOptions options) =>
        new RelationalMessageUpdateStore(this, options.ConnectionString);

    public IMessagePinStore CreateMessagePinStore(DatabaseOptions options) =>
        new RelationalMessagePinStore(this, options.ConnectionString);

    public IChannelLayoutStore CreateChannelLayoutStore(DatabaseOptions options) =>
        new RelationalChannelLayoutStore(this, options.ConnectionString);

    public IMemberBlockStore CreateMemberBlockStore(DatabaseOptions options) =>
        new RelationalMemberBlockStore(this, options.ConnectionString);

    public IMemberProfileStore CreateMemberProfileStore(DatabaseOptions options) =>
        new RelationalMemberProfileStore(this, options.ConnectionString);

    /// <inheritdoc />
    public IAttachmentStore CreateAttachmentStore(DatabaseOptions options) =>
        new RelationalAttachmentStore(this, options.ConnectionString);

    /// <inheritdoc />
    public IReadMarkerStore CreateReadMarkerStore(DatabaseOptions options) =>
        new RelationalReadMarkerStore(this, options.ConnectionString);

    /// <inheritdoc />
    public INotificationMuteStore CreateNotificationMuteStore(DatabaseOptions options) =>
        new RelationalNotificationMuteStore(this, options.ConnectionString);

    /// <inheritdoc />
    public IPushTargetStore CreatePushTargetStore(DatabaseOptions options) =>
        new RelationalPushTargetStore(this, options.ConnectionString);

    /// <inheritdoc />
    public IServerBanStore CreateServerBanStore(DatabaseOptions options) =>
        new RelationalServerBanStore(this, options.ConnectionString);

    /// <inheritdoc />
    public IInviteStore CreateInviteStore(DatabaseOptions options) =>
        new RelationalInviteStore(this, options.ConnectionString);

    /// <inheritdoc />
    public async Task EnsureSchemaAsync(DatabaseOptions options, CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        foreach (var statement in SchemaStatements)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = statement;
            command.CommandType = CommandType.Text;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Every table the schema owns, across all three drivers: the baseline's (each driver's
    /// <see cref="SchemaStatements"/>), the migration ledger, and every table a migration in
    /// <see cref="Migrations.SchemaMigrations.All"/> creates. Kept by hand, and checked by a test that
    /// fails when a migrated database holds a Raindrop table this list does not name.
    /// </summary>
    private static readonly IReadOnlyList<string> TableNames =
    [
        "raindrop_users",
        "raindrop_channels",
        "raindrop_roles",
        "raindrop_member_roles",
        "raindrop_role_permissions",
        "raindrop_text_messages",
        "raindrop_deleted_messages",
        "raindrop_permission_rollouts",
        "raindrop_voice_mutes",
        "raindrop_user_identities",
        "raindrop_devices",
        "raindrop_key_backups",
        "raindrop_identity_vaults",
        "raindrop_authenticators",
        "raindrop_pending_recoveries",
        "raindrop_mls_groups",
        "raindrop_mls_commits",
        "raindrop_mls_key_packages",
        "raindrop_mls_welcomes",
        "raindrop_mls_commit_devices",
        "raindrop_mls_group_resets",
        "raindrop_mls_group_bans",
        "raindrop_encrypted_messages",
        "raindrop_message_reports",
        RelationalMessageReportStore.FilesTable,
        "raindrop_attachments",
        "raindrop_read_markers",
        "raindrop_notification_mutes",
        "raindrop_push_targets",
        MigrationLedgerTable,
        // Created by migrations.
        RelationalServerBanStore.Table,
        RelationalInviteStore.Table,
        RelationalInviteStore.UsesTable,
        RelationalMessageUpdateStore.Table,
        RelationalMessagePinStore.Table,
        RelationalChannelLayoutStore.Table,
        RelationalMemberBlockStore.Table,
        RelationalMemberProfileStore.Table,
        RelationalIdentityReplacementStore.AuthorityTable,
        RelationalIdentityReplacementStore.DisplacedTable
    ];

    /// <inheritdoc />
    /// <remarks>
    /// <c>DROP TABLE IF EXISTS</c> is standard SQL that all three engines accept (SQL Server since
    /// 2016 SP1), so this needs no per-dialect override the way <see cref="SchemaStatements"/> does.
    /// There are no foreign keys anywhere in the schema, so the drop order does not matter.
    /// </remarks>
    public async Task ResetSchemaAsync(DatabaseOptions options, CancellationToken cancellationToken)
    {
        await using var connection = CreateConnection(options.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        foreach (var table in TableNames)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"DROP TABLE IF EXISTS {table}";
            command.CommandType = CommandType.Text;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
