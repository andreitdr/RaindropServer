namespace RaindropServer.Data.Migrations;

/// <summary>
/// Forgets what the password calls and the per-server key backup left behind once they were removed:
/// every account's password hash, and every sealed backup. Nothing reads either any more, so keeping
/// them would only help somebody who copied the database. The column and the table stay, empty: the
/// frozen baseline would create the table again on every start.
/// </summary>
internal sealed class Migration0003ClearLegacyCredentials : SchemaMigration
{
    public override int Version => 3;

    public override string Name => "clear_legacy_credentials";

    // The same SQL in all three dialects.
    public override IReadOnlyList<string> Statements(SqlDialect dialect) =>
    [
        "UPDATE raindrop_users SET password_hash = NULL WHERE password_hash IS NOT NULL",
        "DELETE FROM raindrop_key_backups"
    ];
}
