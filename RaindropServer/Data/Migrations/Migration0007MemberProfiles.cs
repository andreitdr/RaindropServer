namespace RaindropServer.Data.Migrations;

/// <summary>Members' profiles, each sealed on the member's device: the server keeps blobs it cannot read.</summary>
internal sealed class Migration0007MemberProfiles : SchemaMigration
{
    public override int Version => 7;

    public override string Name => "member_profiles";

    public override IReadOnlyList<string> Statements(SqlDialect dialect) => dialect switch
    {
        SqlDialect.Sqlite =>
        [
            """
            CREATE TABLE raindrop_member_profiles (
                user_id        TEXT NOT NULL PRIMARY KEY,
                sealed_profile BLOB NOT NULL,
                updated_at     TEXT NOT NULL
            )
            """
        ],
        SqlDialect.Postgres =>
        [
            """
            CREATE TABLE raindrop_member_profiles (
                user_id        varchar(36) NOT NULL PRIMARY KEY,
                sealed_profile bytea NOT NULL,
                updated_at     timestamptz NOT NULL
            )
            """
        ],
        SqlDialect.SqlServer =>
        [
            """
            CREATE TABLE raindrop_member_profiles (
                user_id        varchar(36) NOT NULL PRIMARY KEY,
                sealed_profile varbinary(max) NOT NULL,
                updated_at     datetime2 NOT NULL
            )
            """
        ],
        _ => throw new ArgumentOutOfRangeException(nameof(dialect))
    };
}
