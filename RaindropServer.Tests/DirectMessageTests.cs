using Microsoft.Extensions.DependencyInjection;
using RaindropServer.Channels;
using RaindropServer.Roles;
using RaindropServer.Users;

namespace RaindropServer.Tests;

/// <summary>Who has blocked whom, on every database under test.</summary>
public class MemberBlockStoreTests
{
    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task A_block_is_kept_once_seen_both_ways_and_lifted(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var store = driver.CreateMemberBlockStore(options);
        var (alice, bob, carol) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        Assert.True(await store.BlockAsync(alice, bob, DateTime.UtcNow, default));
        Assert.False(await store.BlockAsync(alice, bob, DateTime.UtcNow, default));
        Assert.True(await store.EitherBlockedAsync(alice, bob, default));
        Assert.True(await store.EitherBlockedAsync(bob, alice, default));
        Assert.False(await store.EitherBlockedAsync(alice, carol, default));
        Assert.Equal([bob], await store.ListBlockedAsync(alice, default));
        Assert.Empty(await store.ListBlockedAsync(bob, default));

        Assert.True(await store.UnblockAsync(alice, bob, default));
        Assert.False(await store.UnblockAsync(alice, bob, default));
        Assert.False(await store.EitherBlockedAsync(bob, alice, default));
    }
}

/// <summary>
/// Direct messages: one channel per pair, seen and read by its two members and by nobody else — an
/// administrator or the owner included — and closed to posting by a block or by the server's owner.
/// </summary>
public class DirectMessageServiceTests
{
    private sealed record Setup(
        DirectMessageService Direct,
        ChannelService Channels,
        ChannelLayoutService Layout,
        RolePermissionResolver Resolver,
        IUserStore Users,
        IRoleStore Roles,
        ChannelOptions Options,
        RecordingPublisher Events);

    private static async Task<Setup> CreateAsync()
    {
        var (driver, options) = await TestDatabases.OpenAsync("sqlite");
        var users = driver.CreateUserStore(options);
        var roles = driver.CreateRoleStore(options);
        var store = driver.CreateChannelStore(options);
        var layout = driver.CreateChannelLayoutStore(options);
        var blocks = driver.CreateMemberBlockStore(options);
        await RoleService.EnsureBuiltInRolesAsync(roles, new RoleOptions(), null, default);
        var channelOptions = new ChannelOptions();
        var resolver = new RolePermissionResolver(roles, users, new RolePermissionCache(), blocks, channelOptions);
        var events = new RecordingPublisher();
        var channels = new ChannelService(store, resolver, [], events, layout: layout);
        return new Setup(
            new DirectMessageService(channels, store, users, blocks, resolver, channelOptions),
            channels,
            new ChannelLayoutService(channels, store, layout, resolver, events),
            resolver, users, roles, channelOptions, events);
    }

    private static async Task<UserSession> MemberAsync(Setup setup) =>
        Sessions.For((await Sessions.ActiveUserAsync(setup.Users)).UserId);

    private static async Task<UserSession> OwnerAsync(Setup setup)
    {
        var owner = await MemberAsync(setup);
        var role = (await setup.Roles.FindByKindAsync(RoleKind.Owner, default))!;
        await setup.Roles.AssignAsync(new RoleAssignment(owner.UserId, role.RoleId, DateTime.UtcNow, null), default);
        return owner;
    }

    private static async Task<string> CodeOf(Func<Task> act) => (await Assert.ThrowsAsync<ApiException>(act)).Code;

    private static async Task<Permission> InAsync(Setup setup, UserSession who, ChannelSummary channel) =>
        await setup.Resolver.GetAsync(who.UserId,
            (await setup.Channels.ResolveAsync(channel.CreatedBy, channel.ChannelId, null, default)).Channel, default);

    [Fact]
    public async Task One_channel_per_pair_whoever_opens_it()
    {
        var setup = await CreateAsync();
        var (alice, bob) = (await MemberAsync(setup), await MemberAsync(setup));

        var opened = await setup.Direct.OpenAsync(alice, bob.UserId, default);
        Assert.Equal(ChannelTypeNames.Direct, opened.Type);
        Assert.Equal(new[] { alice.UserId, bob.UserId }.Order(), opened.ParticipantIds!.Order());
        Assert.Contains(PermissionNames.Of(Permission.SendMessages).Single(), opened.YourPermissions);

        Assert.Equal(opened.ChannelId, (await setup.Direct.OpenAsync(bob, alice.UserId, default)).ChannelId);
        Assert.Equal(opened.ChannelId, (await setup.Direct.OpenAsync(alice, bob.UserId, default)).ChannelId);
        Assert.Single(setup.Events.Published, e => e.Type == RaindropServer.Events.ServerEventTypes.ChannelCreated);
        Assert.StartsWith("@", opened.Name);
    }

    [Fact]
    public async Task Nobody_else_sees_reads_or_moves_it_not_even_the_owner()
    {
        var setup = await CreateAsync();
        var (alice, bob) = (await MemberAsync(setup), await MemberAsync(setup));
        var owner = await OwnerAsync(setup);
        var channel = await setup.Direct.OpenAsync(alice, bob.UserId, default);

        Assert.Equal(Permission.None, await InAsync(setup, owner, channel));
        Assert.Equal("channel_not_found", await CodeOf(() =>
            setup.Channels.GetAsync(owner, new ChannelRequest(channel.ChannelId), default)));
        Assert.DoesNotContain((await setup.Channels.ListAsync(owner, default)).Channels, c => c.ChannelId == channel.ChannelId);
        Assert.Contains((await setup.Channels.ListAsync(bob, default)).Channels, c => c.ChannelId == channel.ChannelId);

        // Its members cannot manage it either: nobody does.
        var mine = await InAsync(setup, alice, channel);
        Assert.False(mine.Allows(Permission.ManageMessages));
        Assert.False(mine.Allows(Permission.RenameChannels));
        Assert.False(mine.Allows(Permission.DeleteChannels));
        ArrangeChannelsRequest Move(ChannelSummary c) => new([new ChannelPlacement(c.ChannelId, null, 0)], []);
        Assert.Equal("channel_not_found", await CodeOf(() => setup.Layout.ArrangeAsync(owner, Move(channel), default)));

        // And a direct channel has no place in the server's arrangement, even for an owner who is in it.
        var theirs = await setup.Direct.OpenAsync(owner, bob.UserId, default);
        Assert.Equal("invalid_direct", await CodeOf(() => setup.Layout.ArrangeAsync(owner, Move(theirs), default)));
    }

    [Fact]
    public async Task A_block_either_way_stops_posting_and_says_so_to_both_by_their_permissions()
    {
        var setup = await CreateAsync();
        var (alice, bob) = (await MemberAsync(setup), await MemberAsync(setup));
        var channel = await setup.Direct.OpenAsync(alice, bob.UserId, default);

        Assert.True(await setup.Direct.BlockAsync(bob, alice.UserId, default));
        Assert.False(await setup.Direct.BlockAsync(bob, alice.UserId, default));
        Assert.Equal(Permission.ViewChannel, await InAsync(setup, alice, channel));
        Assert.Equal(Permission.ViewChannel, await InAsync(setup, bob, channel));
        Assert.Contains(setup.Events.Published, e => e.Type == ChannelLayoutService.ChannelUpdated);
        Assert.Equal([alice.UserId], await setup.Direct.ListBlockedAsync(bob, default));
        Assert.Empty(await setup.Direct.ListBlockedAsync(alice, default));

        Assert.True(await setup.Direct.UnblockAsync(bob, alice.UserId, default));
        Assert.True((await InAsync(setup, alice, channel)).Allows(Permission.SendMessages));
        Assert.Equal("invalid_direct", await CodeOf(() => setup.Direct.BlockAsync(bob, bob.UserId, default)));
    }

    [Fact]
    public async Task Only_with_another_active_member_and_while_the_server_allows_it()
    {
        var setup = await CreateAsync();
        var (alice, bob) = (await MemberAsync(setup), await MemberAsync(setup));
        var channel = await setup.Direct.OpenAsync(alice, bob.UserId, default);

        Assert.Equal("invalid_direct", await CodeOf(() => setup.Direct.OpenAsync(alice, alice.UserId, default)));
        Assert.Equal("member_not_found", await CodeOf(() => setup.Direct.OpenAsync(alice, Guid.NewGuid(), default)));
        Assert.Equal("member_not_found", await CodeOf(() => setup.Direct.OpenAsync(alice, Guid.Empty, default)));

        setup.Options.AllowDirectMessages = false;
        Assert.Equal("direct_messages_disabled", await CodeOf(() => setup.Direct.OpenAsync(alice, bob.UserId, default)));
        // What was said stays readable; nothing more can be.
        Assert.Equal(Permission.ViewChannel, await InAsync(setup, alice, channel));
    }

    [Fact]
    public async Task The_server_offers_direct_messages()
    {
        await using var server = await GrpcServer.StartAsync();
        Assert.NotNull(server.Services.GetService<DirectMessageService>());
    }

    [Theory]
    [InlineData("OpenDirect")]
    [InlineData("BlockMember")]
    [InlineData("UnblockMember")]
    public void Opening_and_blocking_are_limited_like_other_changes(string method) =>
        Assert.Equal(RaindropServer.Security.RateLimitOptions.ChangesPolicy,
            RaindropServer.Grpc.RateLimitPolicies.For($"/raindrop.v1.ChannelService/{method}"));
}
