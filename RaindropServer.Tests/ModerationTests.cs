using Google.Protobuf.WellKnownTypes;
using Google.Rpc;
using Grpc.Core;
using RaindropServer.Members;
using RaindropServer.Users;
using static RaindropServer.Tests.GrpcTests;
using Proto = RaindropServer.Grpc.Protocol;

namespace RaindropServer.Tests;

/// <summary>Kicking, banning and inviting, over the wire as clients do it.</summary>
public class ModerationTests
{
    /// <summary>A server, its owner, and a moderator holding <paramref name="permissions"/>.</summary>
    private sealed record Setup(
        GrpcServer Server, AuthClock Clock, string OwnerToken, string ModeratorToken, string ModeratorId) : IAsyncDisposable
    {
        public Proto.MemberService.MemberServiceClient Members => new(Server.Channel);
        public Proto.UserService.UserServiceClient Users => new(Server.Channel);

        public ValueTask DisposeAsync() => Server.DisposeAsync();
    }

    private static async Task<Setup> StartAsync(
        string[]? permissions = null, Action<UserOptions>? users = null)
    {
        var clock = new AuthClock { Now = DateTime.UtcNow };
        var server = await GrpcServer.StartAsync(users: users, time: clock);
        var (owner, _) = await server.RegisterAsync();
        var (moderator, moderatorId) = await server.RegisterAsync();

        var roles = new Proto.RoleService.RoleServiceClient(server.Channel);
        var role = await roles.CreateRoleAsync(new Proto.CreateRoleRequest
        {
            Name = "Moderator",
            Permissions = { permissions ?? ["kick_members", "ban_members", "create_invites"] }
        }, GrpcServer.As(owner));
        await roles.AssignRoleAsync(
            new Proto.AssignRoleRequest { UserId = moderatorId, RoleId = role.Role.RoleId }, GrpcServer.As(owner));

        return new Setup(server, clock, owner, moderator, moderatorId);
    }

    private static Task<Proto.RemoveMemberResponse> Kick(Setup setup, string token, string userId, TimeSpan forHow) =>
        setup.Members.RemoveMemberAsync(new Proto.RemoveMemberRequest
        {
            UserId = userId,
            Kind = Proto.RemovalKind.Kick,
            Until = Timestamp.FromDateTime(setup.Clock.Now + forHow)
        }, GrpcServer.As(token)).ResponseAsync;

    private static Task<Proto.RemoveMemberResponse> Ban(Setup setup, string token, string userId, string? reason = null)
    {
        var request = new Proto.RemoveMemberRequest { UserId = userId, Kind = Proto.RemovalKind.Ban };
        if (reason is not null)
            request.Reason = reason;
        return setup.Members.RemoveMemberAsync(request, GrpcServer.As(token)).ResponseAsync;
    }

    private static Task<Proto.RejoinResponse> Rejoin(Setup setup, string userId) =>
        setup.Users.RejoinAsync(new Proto.RejoinRequest { UserId = userId, Password = GrpcServer.Password }).ResponseAsync;

    private static async Task<IReadOnlyList<string>> RosterAsync(Setup setup) =>
        (await setup.Members.ListMembersAsync(new Proto.ListMembersRequest(), GrpcServer.As(setup.OwnerToken)))
        .Members.Select(member => member.UserId).ToList();

    [Fact]
    public async Task A_kicked_member_is_put_out_at_once_and_told_why()
    {
        await using var setup = await StartAsync();
        var (token, userId) = await setup.Server.RegisterAsync();
        var events = new Proto.EventService.EventServiceClient(setup.Server.Channel);
        using var theirs = events.Connect(GrpcServer.As(token));
        using var owners = events.Connect(GrpcServer.As(setup.OwnerToken));
        await NextAsync(theirs);
        await NextAsync(owners);

        var removed = await Kick(setup, setup.ModeratorToken, userId, TimeSpan.FromHours(1));

        Assert.Equal(Proto.RemovalKind.Kick, removed.Ban.Kind);
        Assert.Equal(setup.ModeratorId, removed.Ban.RemovedBy);

        // Their stream says why, so the client does not just sign straight back in.
        var ended = await EndingAsync(theirs);
        Assert.Equal(StatusCode.PermissionDenied, ended.StatusCode);
        Assert.Equal("removed_from_server", ReasonOf(ended));

        var left = await NextAsync(owners, Proto.ServerEvent.EventOneofCase.MemberLeft);
        Assert.Equal(userId, left.MemberLeft.UserId);
        Assert.Equal("kicked", left.MemberLeft.Reason);

        Assert.DoesNotContain(userId, await RosterAsync(setup));
        Assert.Equal("invalid_session", ReasonOf(await Refused(async () =>
            await setup.Users.GetMeAsync(new Proto.GetMeRequest(), GrpcServer.As(token)))));

        var state = await setup.Users.GetUserStatusAsync(new Proto.GetUserStatusRequest { UserId = userId });
        Assert.Equal(Proto.UserState.Removed, state.State);
    }

    [Fact]
    public async Task A_kick_keeps_them_out_until_it_ends_and_then_they_come_back()
    {
        await using var setup = await StartAsync();
        var (_, userId) = await setup.Server.RegisterAsync();
        await Kick(setup, setup.ModeratorToken, userId, TimeSpan.FromHours(1));

        var refused = await Refused(() => Rejoin(setup, userId));
        Assert.Equal(StatusCode.PermissionDenied, refused.StatusCode);
        Assert.Equal("banned", ReasonOf(refused));
        var until = DateTime.Parse(refused.GetRpcStatus()!.GetDetail<ErrorInfo>().Metadata["until"],
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal);
        Assert.InRange(until - setup.Clock.Now, TimeSpan.FromMinutes(59), TimeSpan.FromMinutes(61));

        setup.Clock.Now += TimeSpan.FromHours(2);
        await Rejoin(setup, userId);

        Assert.Contains(userId, await RosterAsync(setup));
        Assert.Empty((await setup.Members.ListBansAsync(new Proto.ListBansRequest(), GrpcServer.As(setup.ModeratorToken))).Bans);
    }

    [Fact]
    public async Task A_ban_lasts_until_it_is_lifted()
    {
        await using var setup = await StartAsync();
        var (_, userId) = await setup.Server.RegisterAsync();
        await Ban(setup, setup.ModeratorToken, userId, "spam");

        // Hours later (sessions lapse after twelve idle hours, so not days), it still holds.
        setup.Clock.Now += TimeSpan.FromHours(8);
        Assert.Equal("banned", ReasonOf(await Refused(() => Rejoin(setup, userId))));

        var bans = await setup.Members.ListBansAsync(new Proto.ListBansRequest(), GrpcServer.As(setup.ModeratorToken));
        var ban = Assert.Single(bans.Bans);
        Assert.Equal(userId, ban.UserId);
        Assert.Equal("spam", ban.Reason);
        Assert.Null(ban.Until);

        var lifted = await setup.Members.UnbanMemberAsync(
            new Proto.UnbanMemberRequest { UserId = userId }, GrpcServer.As(setup.ModeratorToken));
        Assert.True(lifted.Changed);

        await Rejoin(setup, userId);
        Assert.Contains(userId, await RosterAsync(setup));
    }

    [Fact]
    public async Task An_erased_account_cannot_register_its_way_round_a_ban()
    {
        await using var setup = await StartAsync();
        var (token, userId) = await setup.Server.RegisterAsync();
        await setup.Users.LeaveServerAsync(
            new Proto.LeaveServerRequest { PreserveData = false, Password = GrpcServer.Password }, GrpcServer.As(token));

        // Somebody who has already left can still be banned, so that they stay out.
        await Ban(setup, setup.OwnerToken, userId);

        var again = await Refused(async () => await setup.Users.RegisterAsync(new Proto.RegisterRequest
        {
            UserId = userId,
            Username = $"u{Guid.NewGuid():N}"[..16],
            Password = GrpcServer.Password
        }));
        Assert.Equal("banned", ReasonOf(again));
    }

    [Fact]
    public async Task Nobody_removes_an_owner_themselves_or_somebody_who_can_do_more()
    {
        await using var setup = await StartAsync(permissions: ["kick_members"]);
        var owner = (await setup.Users.GetMeAsync(new Proto.GetMeRequest(), GrpcServer.As(setup.OwnerToken))).User.UserId;

        Assert.Equal("cannot_remove_member", ReasonOf(await Refused(() =>
            Kick(setup, setup.ModeratorToken, owner, TimeSpan.FromHours(1)))));
        Assert.Equal("cannot_remove_member", ReasonOf(await Refused(() =>
            Kick(setup, setup.ModeratorToken, setup.ModeratorId, TimeSpan.FromHours(1)))));

        // Somebody who may manage roles can do something this moderator cannot.
        var (_, admin) = await setup.Server.RegisterAsync();
        var roles = new Proto.RoleService.RoleServiceClient(setup.Server.Channel);
        var role = await roles.CreateRoleAsync(
            new Proto.CreateRoleRequest { Name = "Admins", Permissions = { "manage_roles" } }, GrpcServer.As(setup.OwnerToken));
        await roles.AssignRoleAsync(new Proto.AssignRoleRequest { UserId = admin, RoleId = role.Role.RoleId }, GrpcServer.As(setup.OwnerToken));
        Assert.Equal("cannot_remove_member", ReasonOf(await Refused(() =>
            Kick(setup, setup.ModeratorToken, admin, TimeSpan.FromHours(1)))));

        // Kicking is not banning.
        var (_, member) = await setup.Server.RegisterAsync();
        Assert.Equal("missing_permission", ReasonOf(await Refused(() => Ban(setup, setup.ModeratorToken, member))));
    }

    [Fact]
    public async Task A_kick_needs_an_end_within_the_limit_and_a_ban_has_none()
    {
        await using var setup = await StartAsync(users: users => users.MaximumKickDuration = TimeSpan.FromDays(7));
        var (_, member) = await setup.Server.RegisterAsync();

        Assert.Equal("invalid_removal", ReasonOf(await Refused(() =>
            Kick(setup, setup.ModeratorToken, member, TimeSpan.FromDays(8)))));
        Assert.Equal("invalid_removal", ReasonOf(await Refused(() =>
            Kick(setup, setup.ModeratorToken, member, -TimeSpan.FromMinutes(1)))));
        Assert.Equal("invalid_removal", ReasonOf(await Refused(async () =>
            await setup.Members.RemoveMemberAsync(new Proto.RemoveMemberRequest
            {
                UserId = member,
                Kind = Proto.RemovalKind.Ban,
                Until = Timestamp.FromDateTime(setup.Clock.Now.AddDays(1))
            }, GrpcServer.As(setup.ModeratorToken)))));
        Assert.Equal("member_not_found", ReasonOf(await Refused(() =>
            Ban(setup, setup.ModeratorToken, Guid.NewGuid().ToString("D")))));
    }

    [Fact]
    public async Task On_an_invite_only_server_a_new_account_needs_a_code_and_a_code_its_uses()
    {
        await using var setup = await StartWithInvitesAsync();

        var info = await new Proto.ServerService.ServerServiceClient(setup.Server.Channel)
            .GetServerInfoAsync(new Proto.GetServerInfoRequest());
        Assert.Equal("invite", info.Registration);

        Assert.Equal("invite_required", ReasonOf(await Refused(() => setup.Server.RegisterAsync())));
        Assert.Equal("invite_invalid", ReasonOf(await Refused(() => setup.Server.RegisterAsync(inviteCode: "AAAA-BBBB-CCCC-DDDD"))));

        var created = await setup.Members.CreateInviteAsync(
            new Proto.CreateInviteRequest { MaxUses = 1 }, GrpcServer.As(setup.ModeratorToken));
        Assert.Matches("^[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}-[0-9A-Z]{4}$", created.Code);

        // Typed without the dashes and in lower case, it still works.
        await setup.Server.RegisterAsync(inviteCode: created.Code.Replace("-", "").ToLowerInvariant());
        Assert.Equal("invite_invalid", ReasonOf(await Refused(() => setup.Server.RegisterAsync(inviteCode: created.Code))));

        // Used up, it is no longer listed.
        var listed = await setup.Members.ListInvitesAsync(new Proto.ListInvitesRequest(), GrpcServer.As(setup.ModeratorToken));
        Assert.DoesNotContain(listed.Invites, invite => invite.InviteId == created.Invite.InviteId);
    }

    [Fact]
    public async Task A_withdrawn_or_expired_invite_lets_nobody_in_but_members_who_left_come_back_without_one()
    {
        await using var setup = await StartWithInvitesAsync();
        var members = setup.Members;
        var moderator = GrpcServer.As(setup.ModeratorToken);

        var withdrawn = await members.CreateInviteAsync(new Proto.CreateInviteRequest(), moderator);
        Assert.True((await members.RevokeInviteAsync(new Proto.RevokeInviteRequest { InviteId = withdrawn.Invite.InviteId }, moderator)).Changed);
        Assert.Equal("invite_invalid", ReasonOf(await Refused(() => setup.Server.RegisterAsync(inviteCode: withdrawn.Code))));

        var expiring = await members.CreateInviteAsync(
            new Proto.CreateInviteRequest { ExpiresAt = Timestamp.FromDateTime(setup.Clock.Now.AddHours(1)) }, moderator);
        var (token, userId) = await setup.Server.RegisterAsync(inviteCode: expiring.Code);
        setup.Clock.Now += TimeSpan.FromHours(2);
        Assert.Equal("invite_invalid", ReasonOf(await Refused(() => setup.Server.RegisterAsync(inviteCode: expiring.Code))));

        await setup.Users.LeaveServerAsync(
            new Proto.LeaveServerRequest { PreserveData = true, Password = GrpcServer.Password }, GrpcServer.As(token));
        var back = await Rejoin(setup, userId);

        // Inviting is a permission of its own.
        Assert.Equal("missing_permission", ReasonOf(await Refused(async () =>
            await members.CreateInviteAsync(new Proto.CreateInviteRequest(), GrpcServer.As(back.Session.Token)))));
    }

    private static async Task<Setup> StartWithInvitesAsync()
    {
        // The first two accounts register while the server is open; then it closes to invites only.
        var options = new UserOptions();
        var setup = await StartAsync(users: users => options = users);
        options.Registration = RegistrationMode.Invite;
        return setup;
    }

    [Fact]
    public void Invite_codes_are_read_the_way_people_type_them()
    {
        var code = InviteCodes.Generate();

        Assert.Equal(InviteCodes.Hash(code), InviteCodes.Hash(code.Replace("-", " ").ToLowerInvariant()));
        Assert.Equal(InviteCodes.Hash("0000-1111"), InviteCodes.Hash("oooo-IiLl"));
        Assert.NotEqual(InviteCodes.Hash(code), InviteCodes.Hash(InviteCodes.Generate()));
    }
}

/// <summary>The ban list and invites, on every database under test.</summary>
public class ModerationStoreTests
{
    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task Of_many_people_racing_for_an_invites_last_use_exactly_one_gets_in(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var invites = driver.CreateInviteStore(options);
        var now = DateTime.UtcNow;
        var code = InviteCodes.Generate();
        var invite = new InviteRecord(Guid.NewGuid(), InviteCodes.Hash(code), null, now, now.AddDays(1), 2, 0, null);
        await invites.InsertAsync(invite, default);

        var attempts = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ =>
            invites.TryUseAsync(InviteCodes.Hash(code), Guid.NewGuid(), now, default)));

        Assert.Equal(2, attempts.Count(used => used == invite.InviteId));
        Assert.Equal(2, (await invites.FindAsync(invite.InviteId, default))!.Uses);
        Assert.Null(await invites.TryUseAsync(InviteCodes.Hash(code), Guid.NewGuid(), now, default));

        Assert.True(await invites.RevokeAsync(invite.InviteId, now, default));
        Assert.False(await invites.RevokeAsync(invite.InviteId, now, default));
    }

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task Removing_somebody_again_replaces_their_removal(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var bans = driver.CreateServerBanStore(options);
        var userId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        await bans.PutAsync(new ServerBanRecord(userId, RemovalKind.Kick, now.AddHours(1), null, Guid.NewGuid(), now), default);
        await bans.PutAsync(new ServerBanRecord(userId, RemovalKind.Ban, null, "for good", null, now), default);

        var stored = await bans.FindAsync(userId, default);
        Assert.Equal(RemovalKind.Ban, stored!.Kind);
        Assert.Null(stored.UntilUtc);
        Assert.Null(stored.RemovedBy);
        Assert.Equal("for good", stored.Reason);
        Assert.Contains(await bans.ListAsync(default), ban => ban.UserId == userId);

        Assert.True(await bans.DeleteAsync(userId, default));
        Assert.Null(await bans.FindAsync(userId, default));
    }
}
