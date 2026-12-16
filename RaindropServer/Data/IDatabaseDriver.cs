using RaindropServer.Attachments;
using RaindropServer.Channels;
using RaindropServer.Channels.Text;
using RaindropServer.Channels.Voice;
using RaindropServer.Data.Migrations;
using RaindropServer.E2ee;
using RaindropServer.Members;
using RaindropServer.Notifications;
using RaindropServer.Roles;
using RaindropServer.Users;

namespace RaindropServer.Data;

/// <summary>
/// A database module. Implement this in its own assembly to teach Raindrop about another database;
/// the server discovers drivers automatically (see <see cref="DatabaseDriverRegistry"/>) and uses
/// whichever one the server owner enabled by name.
/// </summary>
/// <remarks>
/// Most drivers will not implement this directly — deriving from
/// <see cref="Relational.RelationalDatabaseDriver"/> leaves only a connection factory and the
/// schema DDL to write.
/// </remarks>
public interface IDatabaseDriver
{
    /// <summary>
    /// The name a server owner puts in their configuration to enable this driver, e.g. "postgres".
    /// Matched case-insensitively and required to be unique across installed drivers.
    /// </summary>
    string Name { get; }

    /// <summary>Creates the user persistence backed by this database.</summary>
    IUserStore CreateUserStore(DatabaseOptions options);

    /// <summary>Creates the channel persistence backed by this database.</summary>
    IChannelStore CreateChannelStore(DatabaseOptions options);

    /// <summary>Creates the persistence for roles and for which members hold them.</summary>
    IRoleStore CreateRoleStore(DatabaseOptions options);

    /// <summary>
    /// Creates the persistence for the messages in text channels. One factory per kind of channel
    /// content: a voice call itself is never stored, only the moderation that outlives it — see
    /// <see cref="CreateVoiceMuteStore"/>.
    /// </summary>
    ITextMessageStore CreateTextMessageStore(DatabaseOptions options);

    /// <summary>
    /// Creates the persistence for the original text of deleted messages — the copy kept for the
    /// server owner when a message or a whole channel is deleted.
    /// </summary>
    IDeletedMessageStore CreateDeletedMessageStore(DatabaseOptions options);

    /// <summary>
    /// Creates the persistence for members muted in every voice call by a moderator — the one piece
    /// of voice state that has to survive a restart.
    /// </summary>
    IVoiceMuteStore CreateVoiceMuteStore(DatabaseOptions options);

    /// <summary>
    /// Creates the persistence for users' public identity keys and their devices — what end-to-end
    /// encryption needs the server to remember. Drivers derived from
    /// <see cref="Relational.RelationalDatabaseDriver"/> get it for free; the default refuses, so a
    /// driver written before end-to-end encryption still loads and fails only when this is used.
    /// </summary>
    IDeviceStore CreateDeviceStore(DatabaseOptions options) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support end-to-end encryption devices.");

    /// <summary>Creates the persistence for identity vaults. Same default as <see cref="CreateDeviceStore"/>.</summary>
    IIdentityVaultStore CreateIdentityVaultStore(DatabaseOptions options) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support identity vaults.");

    /// <summary>Creates the persistence for authenticators. Same default as <see cref="CreateDeviceStore"/>.</summary>
    IAuthenticatorStore CreateAuthenticatorStore(DatabaseOptions options) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support authenticators.");

    /// <summary>
    /// Creates the persistence for devices waiting to be let in without an authenticator code. Same
    /// default as <see cref="CreateDeviceStore"/>.
    /// </summary>
    IRecoveryStore CreateRecoveryStore(DatabaseOptions options) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support recovery waits.");

    /// <summary>
    /// Creates the persistence behind replacing an identity with the recovery words. Same default as
    /// <see cref="CreateDeviceStore"/>.
    /// </summary>
    IIdentityReplacementStore CreateIdentityReplacementStore(DatabaseOptions options) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support replacing an identity.");

    /// <summary>
    /// Creates the MLS delivery service's persistence for groups and their commit logs. Same default
    /// as <see cref="CreateDeviceStore"/>.
    /// </summary>
    IMlsGroupStore CreateMlsGroupStore(DatabaseOptions options) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support end-to-end encrypted groups.");

    /// <summary>Creates the persistence for devices' MLS key packages. Same default as <see cref="CreateDeviceStore"/>.</summary>
    IKeyPackageStore CreateKeyPackageStore(DatabaseOptions options) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support MLS key packages.");

    /// <summary>Creates the persistence for pending MLS Welcomes. Same default as <see cref="CreateDeviceStore"/>.</summary>
    IWelcomeStore CreateWelcomeStore(DatabaseOptions options) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support MLS Welcomes.");

    /// <summary>Creates the persistence for reported messages. Same default as <see cref="CreateDeviceStore"/>.</summary>
    IMessageReportStore CreateMessageReportStore(DatabaseOptions options) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support message reports.");

    /// <summary>Creates the persistence for updates to messages. Same default as <see cref="CreateDeviceStore"/>.</summary>
    IMessageUpdateStore CreateMessageUpdateStore(DatabaseOptions options) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support updates to messages.");

    /// <summary>Creates the persistence for pinned messages. Same default as <see cref="CreateDeviceStore"/>.</summary>
    IMessagePinStore CreateMessagePinStore(DatabaseOptions options) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support pinned messages.");

    /// <summary>
    /// Creates the persistence for channel categories and for where channels sit. Same default as
    /// <see cref="CreateDeviceStore"/>.
    /// </summary>
    IChannelLayoutStore CreateChannelLayoutStore(DatabaseOptions options) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support arranging channels.");

    /// <summary>Creates the persistence for who has blocked whom. Same default as <see cref="CreateDeviceStore"/>.</summary>
    IMemberBlockStore CreateMemberBlockStore(DatabaseOptions options) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support blocking members.");

    /// <summary>Creates the persistence for members' sealed profiles. Same default as <see cref="CreateDeviceStore"/>.</summary>
    IMemberProfileStore CreateMemberProfileStore(DatabaseOptions options) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support member profiles.");

    /// <summary>
    /// Creates the persistence for attachment records — the encrypted files added to messages. Only the
    /// records: the bytes are kept by an <see cref="IAttachmentStorage"/>. Same default as
    /// <see cref="CreateDeviceStore"/>.
    /// </summary>
    IAttachmentStore CreateAttachmentStore(DatabaseOptions options) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support attachments.");

    /// <summary>
    /// Creates the persistence for accounts' read markers. Same default as <see cref="CreateDeviceStore"/>.
    /// </summary>
    IReadMarkerStore CreateReadMarkerStore(DatabaseOptions options) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support read markers.");

    /// <summary>
    /// Creates the persistence for accounts' notification mutes. Same default as <see cref="CreateDeviceStore"/>.
    /// </summary>
    INotificationMuteStore CreateNotificationMuteStore(DatabaseOptions options) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support notification mutes.");

    /// <summary>
    /// Creates the persistence for devices' push targets. Same default as <see cref="CreateDeviceStore"/>.
    /// </summary>
    IPushTargetStore CreatePushTargetStore(DatabaseOptions options) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support push targets.");

    /// <summary>
    /// Creates the persistence for the server's ban list. Same default as <see cref="CreateDeviceStore"/>.
    /// </summary>
    IServerBanStore CreateServerBanStore(DatabaseOptions options) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support removing members.");

    /// <summary>
    /// Creates the persistence for invites. Same default as <see cref="CreateDeviceStore"/>.
    /// </summary>
    IInviteStore CreateInviteStore(DatabaseOptions options) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support invites.");

    /// <summary>
    /// Creates any missing tables and indexes of the baseline schema — the schema as it stood before
    /// migrations existed, frozen since; every later change is a migration (<see cref="MigrateSchemaAsync"/>).
    /// Must be idempotent: it runs on every startup unless <see cref="DatabaseOptions.AutoCreateSchema"/>
    /// is turned off.
    /// </summary>
    Task EnsureSchemaAsync(DatabaseOptions options, CancellationToken cancellationToken);

    /// <summary>
    /// Where the database stands against this build's schema migrations
    /// (<see cref="SchemaMigrations.All"/>), changing nothing. The default says there are none to run,
    /// so a driver that is not relational still loads.
    /// </summary>
    Task<SchemaStatus> GetSchemaStatusAsync(DatabaseOptions options, CancellationToken cancellationToken) =>
        Task.FromResult(SchemaStatus.Unversioned);

    /// <summary>
    /// Applies the schema migrations the database has not had yet, after <see cref="EnsureSchemaAsync"/>
    /// has created the baseline. Refuses (<see cref="SchemaVersionException"/>) a database a newer build
    /// has migrated. Same default as <see cref="GetSchemaStatusAsync"/>.
    /// </summary>
    Task<SchemaMigrationResult> MigrateSchemaAsync(DatabaseOptions options, CancellationToken cancellationToken) =>
        Task.FromResult(SchemaMigrationResult.None);

    /// <summary>
    /// Drops every table this driver owns, if present — the dev-only counterpart to
    /// <see cref="EnsureSchemaAsync"/>, run before it when <see cref="DatabaseOptions.WipeOnStartup"/>
    /// starts the server from an empty database. Must tolerate a database that is already empty. The
    /// default refuses, so a driver written before this existed still loads and only fails if a server
    /// owner actually asks it to wipe.
    /// </summary>
    Task ResetSchemaAsync(DatabaseOptions options, CancellationToken cancellationToken) =>
        throw new NotSupportedException($"The '{Name}' database driver does not support resetting its schema.");
}
