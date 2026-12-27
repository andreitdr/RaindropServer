namespace RaindropServer.Data.Migrations;

/// <summary>
/// Removes the profiles that earlier builds left behind for erased accounts: the retention sweep erased an
/// account without deleting its sealed profile.
/// </summary>
internal sealed class Migration0013ErasedMemberProfiles : SchemaMigration
{
    public override int Version => 13;

    public override string Name => "erased_member_profiles";

    // The same SQL in all three dialects. 2 is UserStatus.Erased, as raindrop_users.status stores it.
    public override IReadOnlyList<string> Statements(SqlDialect dialect) =>
    [
        "DELETE FROM raindrop_member_profiles WHERE user_id IN (SELECT user_id FROM raindrop_users WHERE status = 2)"
    ];
}
