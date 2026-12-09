using System.Net;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using RaindropServer.Data;
using RaindropServer.Data.Sqlite;
using RaindropServer.E2ee;
using RaindropServer.Security;
using RaindropServer.Users;
using static RaindropServer.Tests.GrpcTests;
using Proto = RaindropServer.Grpc.Protocol;

namespace RaindropServer.Tests;

/// <summary>
/// What removing the password calls had to keep closed: an erased account's id cannot be taken over by
/// another identity, the migration forgets the old credentials, and the per-address limit counts an
/// IPv6 network as one caller.
/// </summary>
public class SecurityCleanupTests
{
    private static Task<Proto.LeaveServerResponse> EraseAsync(GrpcServer server, string token) =>
        new Proto.UserService.UserServiceClient(server.Channel).LeaveServerAsync(
            new Proto.LeaveServerRequest { PreserveData = false }, GrpcServer.As(token)).ResponseAsync;

    [Fact]
    public async Task An_erased_account_s_id_comes_back_only_with_its_own_identity()
    {
        await using var server = await GrpcServer.StartAsync();
        var (owner, _) = await server.RegisterAsync();
        var (token, userId) = await server.RegisterAsync();

        // A moderator, so there is something worth taking over.
        var roles = new Proto.RoleService.RoleServiceClient(server.Channel);
        var role = await roles.CreateRoleAsync(
            new Proto.CreateRoleRequest { Name = "Moderator", Permissions = { "kick_members" } }, GrpcServer.As(owner));
        await roles.AssignRoleAsync(
            new Proto.AssignRoleRequest { UserId = userId, RoleId = role.Role.RoleId }, GrpcServer.As(owner));
        await EraseAsync(server, token);

        // Somebody else's identity, certifying a device for that id, is refused and writes nothing.
        var impostor = new TestIdentity(Guid.Parse(userId)).NewDevice();
        var refused = await Refused(() => server.SignInAsync(impostor, username: $"u{Guid.NewGuid():N}"[..16]));
        Assert.Equal("invalid_credentials", ReasonOf(refused));
        var store = server.Services.GetRequiredService<IUserStore>();
        Assert.Equal(UserStatus.Erased, (await store.FindByIdAsync(Guid.Parse(userId), default))!.Status);

        // The identity it belonged to registers it again, from a new device, without its old roles.
        var back = await server.SignInAsync(server.DeviceOf(userId).Owner.NewDevice(), username: $"u{Guid.NewGuid():N}"[..16]);
        Assert.Equal(userId, back.User.UserId);
        var held = await roles.GetMemberRolesAsync(
            new Proto.GetMemberRolesRequest { UserId = userId }, GrpcServer.As(back.Token));
        Assert.DoesNotContain(held.Roles, held => held.RoleId == role.Role.RoleId);
    }

    [Fact]
    public async Task Erasing_an_account_revokes_its_devices_even_when_its_retention_runs_out()
    {
        await using var server = await GrpcServer.StartAsync(users: users => users.DataRetentionAfterLeaving = TimeSpan.FromDays(1));
        await server.RegisterAsync();
        var (token, userId) = await server.RegisterAsync();
        await new Proto.UserService.UserServiceClient(server.Channel).LeaveServerAsync(
            new Proto.LeaveServerRequest { PreserveData = true }, GrpcServer.As(token));

        var store = server.Services.GetRequiredService<IUserStore>();
        var preserved = (await store.FindByIdAsync(Guid.Parse(userId), default))!;
        await store.UpdateAsync(preserved with { DataExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1) }, default);

        var sweep = server.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>()
            .OfType<RetentionCleanupService>().Single();
        Assert.Equal(1, await sweep.SweepAsync(default));

        var devices = server.Services.GetRequiredService<IDeviceStore>();
        Assert.Empty(await devices.ListDevicesAsync([Guid.Parse(userId)], includeRevoked: false, default));
        Assert.NotNull(await devices.FindIdentityAsync(Guid.Parse(userId), default));
    }

    [Fact]
    public async Task The_migration_forgets_password_hashes_and_key_backups()
    {
        var driver = new SqliteDatabaseDriver();
        var options = new DatabaseOptions
        {
            Provider = "sqlite",
            ConnectionString = $"Data Source={Path.Combine(Path.GetTempPath(), $"raindrop-credentials-{Guid.NewGuid():N}.db")}"
        };
        await driver.EnsureSchemaAsync(options, default);

        // What an older build left: an account with a password, and a sealed backup.
        await using (var connection = new SqliteConnection(options.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                "INSERT INTO raindrop_users (user_id, username, username_normalized, password_hash, status, created_at) " +
                "VALUES ('7c9e6679-7425-40de-944b-e07fc1f90ae7', 'old', 'old', 'pbkdf2-sha256$1$aa$bb', 0, '2026-01-01T00:00:00Z');" +
                "INSERT INTO raindrop_key_backups (user_id, blob_data, updated_at) " +
                "VALUES ('7c9e6679-7425-40de-944b-e07fc1f90ae7', x'0102', '2026-01-01T00:00:00Z');";
            await command.ExecuteNonQueryAsync();
        }

        await driver.MigrateSchemaAsync(options, default);

        await using var check = new SqliteConnection(options.ConnectionString);
        await check.OpenAsync();
        await using var query = check.CreateCommand();
        query.CommandText =
            "SELECT (SELECT COUNT(*) FROM raindrop_users WHERE password_hash IS NOT NULL), " +
            "(SELECT COUNT(*) FROM raindrop_key_backups), (SELECT COUNT(*) FROM raindrop_users)";
        await using var reader = await query.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(0, reader.GetInt64(0));
        Assert.Equal(0, reader.GetInt64(1));
        Assert.Equal(1, reader.GetInt64(2)); // the account itself stays
    }

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2:ffff:ffff:ffff:ffff", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:3::1", "2001:db8:1:3::/64")]
    [InlineData("::1", "::1")]
    public void An_ipv6_network_is_one_caller(string address, string caller) =>
        Assert.Equal(caller, CallerAddress.Of(IPAddress.Parse(address)));

    [Fact]
    public void A_call_with_no_address_is_local() => Assert.Equal("local", CallerAddress.Of(null));
}
