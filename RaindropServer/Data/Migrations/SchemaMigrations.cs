namespace RaindropServer.Data.Migrations;

/// <summary>
/// Every schema migration this build knows, oldest first. The list is in code on purpose, like
/// <see cref="Roles.PermissionRollouts"/>: what a database needs is decided by the build that runs it,
/// never by a setting an owner might have an old copy of.
/// </summary>
public static class SchemaMigrations
{
    /// <summary>The migrations, numbered 1, 2, 3… with no gaps.</summary>
    public static IReadOnlyList<SchemaMigration> All { get; } = Checked(
    [
        new Migration0001ServerBans(),
        new Migration0002Invites(),
        new Migration0003ClearLegacyCredentials(),
        new Migration0004MessageUpdates(),
        new Migration0005MessagePins(),
        new Migration0006ChannelLayout(),
        new Migration0007DirectMessages(),
        new Migration0008MemberProfiles(),
        new Migration0009DisappearingMessages(),
        new Migration0010ReportStatus(),
        new Migration0011IdentityReplacement(),
        new Migration0012ReportFiles(),
        new Migration0013ErasedMemberProfiles()
    ]);

    /// <summary>
    /// Refuses a list whose versions are not exactly 1, 2, 3…, in order. A gap or a duplicate is a
    /// mistake in this build, and finding it at startup beats a database that silently skipped one.
    /// </summary>
    public static IReadOnlyList<SchemaMigration> Checked(IReadOnlyList<SchemaMigration> migrations)
    {
        for (var i = 0; i < migrations.Count; i++)
        {
            if (migrations[i].Version != i + 1)
                throw new InvalidOperationException(
                    $"Schema migration '{migrations[i]}' is number {migrations[i].Version} but sits at position {i + 1}; " +
                    "migrations must be numbered 1, 2, 3… in order, with no gaps.");

            if (string.IsNullOrWhiteSpace(migrations[i].Name))
                throw new InvalidOperationException($"Schema migration {migrations[i].Version} has no name.");
        }

        return migrations;
    }
}
