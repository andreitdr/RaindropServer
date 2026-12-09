using Microsoft.Extensions.DependencyInjection;
using RaindropServer.Channels;
using RaindropServer.Roles;
using RaindropServer.Users;

namespace RaindropServer.Tests;

/// <summary>Where categories and channel places are kept, on every database under test.</summary>
public class ChannelLayoutStoreTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task Channels_and_categories_move_together_and_a_removed_category_lets_its_channels_go(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var store = driver.CreateChannelLayoutStore(options);
        var channels = driver.CreateChannelStore(options);
        var (a, b) = (await Sessions.ChannelAsync(channels, Guid.NewGuid()), await Sessions.ChannelAsync(channels, Guid.NewGuid()));
        var food = new ChannelCategoryRecord(Guid.NewGuid(), "Food", 3, Start);
        var work = new ChannelCategoryRecord(Guid.NewGuid(), "Work", 4, Start);
        await store.InsertCategoryAsync(food, default);
        await store.InsertCategoryAsync(work, default);

        await store.ArrangeAsync(
            [new ChannelPlacement(a.ChannelId, food.CategoryId, 7), new ChannelPlacement(b.ChannelId, null, 2),
             new ChannelPlacement(Guid.NewGuid(), null, 1)],
            [new CategoryPlacement(work.CategoryId, 1), new CategoryPlacement(Guid.NewGuid(), 1)], default);

        var movedA = (await channels.FindByIdAsync(a.ChannelId, default))!;
        Assert.Equal((food.CategoryId, 7), (movedA.CategoryId, movedA.Position));
        Assert.Equal((null, 2), ((await channels.FindByIdAsync(b.ChannelId, default))!.CategoryId, (await channels.FindByIdAsync(b.ChannelId, default))!.Position));
        var mine = (await store.ListCategoriesAsync(default)).Where(c => c.CategoryId == food.CategoryId || c.CategoryId == work.CategoryId);
        Assert.Equal([work with { Position = 1 }, food], mine);

        // Renaming or retitling a channel leaves where it sits alone.
        await channels.UpdateAsync(movedA with { Name = "x" + a.Name, NameNormalized = "x" + a.Name, Topic = "about", Position = 0, CategoryId = null }, default);
        var renamed = (await channels.FindByIdAsync(a.ChannelId, default))!;
        Assert.Equal((food.CategoryId, 7, "about"), (renamed.CategoryId, renamed.Position, renamed.Topic));

        Assert.True(await store.RenameCategoryAsync(food.CategoryId, "Lunch", default));
        Assert.False(await store.RenameCategoryAsync(Guid.NewGuid(), "Lunch", default));
        Assert.True(await store.DeleteCategoryAsync(food.CategoryId, default));
        Assert.False(await store.DeleteCategoryAsync(food.CategoryId, default));
        Assert.Null((await channels.FindByIdAsync(a.ChannelId, default))!.CategoryId);

        // Put in a category that is gone: in none.
        await store.ArrangeAsync([new ChannelPlacement(b.ChannelId, food.CategoryId, 5)], [], default);
        Assert.Null((await channels.FindByIdAsync(b.ChannelId, default))!.CategoryId);
    }
}

/// <summary>Arranging channels, categories and topics: who may, what is refused, and who hears what.</summary>
public class ChannelLayoutServiceTests
{
    private const Permission Member = Permission.ViewChannel | Permission.SendMessages;
    private const Permission Arranger = Member | Permission.RenameChannels | Permission.CreateChannels;

    /// <summary>Permissions per member, and channels hidden from some of them.</summary>
    private sealed class Resolver : IPermissionResolver
    {
        public Dictionary<Guid, Permission> Granted { get; } = [];
        public HashSet<(Guid User, Guid Channel)> Hidden { get; } = [];

        public Task<Permission> GetAsync(Guid userId, ChannelRecord? channel, CancellationToken cancellationToken) =>
            Task.FromResult(channel is not null && Hidden.Contains((userId, channel.ChannelId))
                ? Permission.None
                : Granted.GetValueOrDefault(userId));
    }

    private sealed record Setup(ChannelService Channels, ChannelLayoutService Layout, Resolver Permissions, RecordingPublisher Events);

    private static async Task<Setup> CreateAsync()
    {
        var (driver, options) = await TestDatabases.OpenAsync("sqlite");
        var store = driver.CreateChannelStore(options);
        var layout = driver.CreateChannelLayoutStore(options);
        var permissions = new Resolver();
        var events = new RecordingPublisher();
        var channels = new ChannelService(store, permissions, [new FakeModule()], events, layout: layout);
        return new Setup(channels, new ChannelLayoutService(channels, store, layout, permissions, events), permissions, events);
    }

    private sealed class FakeModule : IChannelModule
    {
        public ChannelType Type => ChannelType.Text;
        public Task DeleteContentsAsync(ChannelDeletion deletion, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static UserSession MemberOf(Setup setup, Permission granted)
    {
        var session = Sessions.For(Guid.NewGuid(), Guid.NewGuid());
        setup.Permissions.Granted[session.UserId] = granted;
        return session;
    }

    private static Task<ChannelSummary> CreateAsync(Setup setup, UserSession by, string name) =>
        setup.Channels.CreateAsync(by, new CreateChannelRequest("text", name), default);

    private static async Task<string> CodeOf(Func<Task> call) =>
        (await Assert.ThrowsAsync<ApiException>(call)).Code;

    private static async Task<List<string>> NamesAsync(Setup setup, UserSession reader) =>
        (await setup.Channels.ListAsync(reader, default)).Channels.Select(c => c.Name).ToList();

    [Fact]
    public async Task New_channels_go_at_the_end_and_the_list_follows_the_arrangement()
    {
        var setup = await CreateAsync();
        var admin = MemberOf(setup, Arranger);
        var zebra = await CreateAsync(setup, admin, "zebra");
        var apple = await CreateAsync(setup, admin, "apple");
        var mango = await CreateAsync(setup, admin, "mango");
        Assert.Equal(["zebra", "apple", "mango"], await NamesAsync(setup, admin));

        var food = await setup.Layout.CreateCategoryAsync(admin, "  Food ", default);
        Assert.Equal("Food", food.Name);
        var later = await setup.Layout.CreateCategoryAsync(admin, "Later", default);
        Assert.True(later.Position > food.Position);

        var layout = await setup.Layout.ArrangeAsync(admin, new ArrangeChannelsRequest(
            [new ChannelPlacement(apple.ChannelId, food.CategoryId, 1), new ChannelPlacement(mango.ChannelId, food.CategoryId, 0),
             new ChannelPlacement(zebra.ChannelId, later.CategoryId, 0)],
            [new CategoryPlacement(later.CategoryId, 0), new CategoryPlacement(food.CategoryId, 1)]), default);

        var listed = await setup.Channels.ListAsync(admin, default);
        Assert.Equal(["zebra", "mango", "apple"], listed.Channels.Select(c => c.Name));
        Assert.Equal([later.CategoryId, food.CategoryId], listed.Categories!.Select(c => c.CategoryId));
        Assert.Equal(food.CategoryId, listed.Channels[2].CategoryId);
        Assert.Equal(listed.Channels.Select(c => c.ChannelId), layout.Channels.Select(p => p.ChannelId));

        // A channel made now goes at the end of those in no category, which come first.
        await CreateAsync(setup, admin, "new");
        Assert.Equal("new", (await NamesAsync(setup, admin))[0]);

        // Removing a category keeps its channels, in none.
        Assert.True(await setup.Layout.DeleteCategoryAsync(admin, food.CategoryId, default));
        Assert.False(await setup.Layout.DeleteCategoryAsync(admin, food.CategoryId, default));
        Assert.All((await setup.Channels.ListAsync(admin, default)).Channels.Where(c => c.Name is "mango" or "apple"),
            c => Assert.Null(c.CategoryId));
        Assert.Equal("Soon", (await setup.Layout.RenameCategoryAsync(admin, later.CategoryId, "Soon", default)).Name);
    }

    [Fact]
    public async Task Arranging_needs_rename_channels_and_sensible_places()
    {
        var setup = await CreateAsync();
        var admin = MemberOf(setup, Arranger);
        var member = MemberOf(setup, Member);
        var channel = await CreateAsync(setup, admin, "general");
        var category = await setup.Layout.CreateCategoryAsync(admin, "Main", default);
        ArrangeChannelsRequest Move(int position, Guid? into = null) =>
            new([new ChannelPlacement(channel.ChannelId, into, position)], []);

        Assert.Equal("missing_permission", await CodeOf(() => setup.Layout.ArrangeAsync(member, Move(1), default)));
        Assert.Equal("missing_permission", await CodeOf(() => setup.Layout.CreateCategoryAsync(member, "x", default)));
        Assert.Equal("missing_permission", await CodeOf(() => setup.Layout.RenameCategoryAsync(member, category.CategoryId, "x", default)));
        Assert.Equal("missing_permission", await CodeOf(() => setup.Layout.DeleteCategoryAsync(member, category.CategoryId, default)));
        Assert.Equal("missing_permission", await CodeOf(() =>
            setup.Layout.SetTopicAsync(member, new SetChannelTopicRequest(channel.ChannelId, "x"), default)));

        Assert.Equal("invalid_arrangement", await CodeOf(() => setup.Layout.ArrangeAsync(admin, Move(-1), default)));
        Assert.Equal("invalid_arrangement", await CodeOf(() => setup.Layout.ArrangeAsync(admin, Move(100_001), default)));
        Assert.Equal("invalid_arrangement", await CodeOf(() => setup.Layout.ArrangeAsync(admin,
            new ArrangeChannelsRequest([new ChannelPlacement(channel.ChannelId, null, 1), new ChannelPlacement(channel.ChannelId, null, 2)], []), default)));
        Assert.Equal("invalid_arrangement", await CodeOf(() => setup.Layout.ArrangeAsync(admin,
            new ArrangeChannelsRequest(Enumerable.Range(0, 501).Select(_ => new ChannelPlacement(Guid.NewGuid(), null, 0)).ToList(), []), default)));
        Assert.Equal("category_not_found", await CodeOf(() => setup.Layout.ArrangeAsync(admin, Move(1, Guid.NewGuid()), default)));
        Assert.Equal("category_not_found", await CodeOf(() => setup.Layout.RenameCategoryAsync(admin, Guid.NewGuid(), "x", default)));
        Assert.Equal("channel_not_found", await CodeOf(() => setup.Layout.ArrangeAsync(admin,
            new ArrangeChannelsRequest([new ChannelPlacement(Guid.NewGuid(), null, 0)], []), default)));

        foreach (var name in new[] { "", "   ", new string('x', 65), "two\nlines" })
            Assert.Equal("invalid_category_name", await CodeOf(() => setup.Layout.CreateCategoryAsync(admin, name, default)));

        for (var i = 1; i < ChannelLayoutService.MaximumCategories; i++)
            await setup.Layout.CreateCategoryAsync(admin, $"c{i}", default);
        Assert.Equal("too_many_categories", await CodeOf(() => setup.Layout.CreateCategoryAsync(admin, "one more", default)));
    }

    [Fact]
    public async Task A_topic_is_set_cleaned_cleared_and_announced()
    {
        var setup = await CreateAsync();
        var admin = MemberOf(setup, Arranger);
        var channel = await CreateAsync(setup, admin, "general");

        var set = await setup.Layout.SetTopicAsync(admin, new SetChannelTopicRequest(channel.ChannelId, "  Plans\nfor today "), default);
        Assert.Equal("Plans for today", set.Topic);
        Assert.Equal("Plans for today", (await setup.Channels.GetAsync(admin, new ChannelRequest(channel.ChannelId), default)).Topic);
        var (_, data, _) = setup.Events.Published.Last(e => e.Type == ChannelLayoutService.ChannelUpdated);
        Assert.Equal("Plans for today", Assert.IsType<ChannelSummary>(data).Topic);

        Assert.Equal("topic_too_long", await CodeOf(() =>
            setup.Layout.SetTopicAsync(admin, new SetChannelTopicRequest(channel.ChannelId, new string('x', 1025)), default)));
        Assert.Null((await setup.Layout.SetTopicAsync(admin, new SetChannelTopicRequest(channel.ChannelId, " "), default)).Topic);
    }

    [Fact]
    public async Task The_arrangement_each_member_hears_names_only_the_channels_they_see()
    {
        var (driver, options) = await TestDatabases.OpenAsync("sqlite");
        var store = driver.CreateChannelStore(options);
        var layoutStore = driver.CreateChannelLayoutStore(options);
        var permissions = new Resolver();
        var events = new CapturingPublisher();
        var channels = new ChannelService(store, permissions, [new FakeModule()], events, layout: layoutStore);
        var layout = new ChannelLayoutService(channels, store, layoutStore, permissions, events);
        var admin = Sessions.For(Guid.NewGuid());
        var member = Sessions.For(Guid.NewGuid());
        permissions.Granted[admin.UserId] = Arranger;
        permissions.Granted[member.UserId] = Member;
        var open = await channels.CreateAsync(admin, new CreateChannelRequest("text", "open"), default);
        var secret = await channels.CreateAsync(admin, new CreateChannelRequest("text", "secret"), default);
        permissions.Hidden.Add((member.UserId, secret.ChannelId));

        await layout.CreateCategoryAsync(admin, "Main", default);

        var project = Assert.IsType<RaindropServer.Events.EventProjection<ChannelLayout>>(events.Projections.Last());
        Assert.Equal([open.ChannelId], (await project(member.UserId, default))!.Channels.Select(p => p.ChannelId));
        Assert.Equal([open.ChannelId, secret.ChannelId], (await project(admin.UserId, default))!.Channels.Select(p => p.ChannelId));
        Assert.Single((await project(member.UserId, default))!.Categories);
        // And the member cannot move what they cannot see, even when allowed to arrange.
        permissions.Granted[member.UserId] = Arranger;
        Assert.Equal("channel_not_found", await CodeOf(() => layout.ArrangeAsync(member,
            new ArrangeChannelsRequest([new ChannelPlacement(secret.ChannelId, null, 0)], []), default)));
    }

    /// <summary>Keeps what each per-recipient event would send.</summary>
    private sealed class CapturingPublisher : RaindropServer.Events.IEventPublisher
    {
        public List<object> Projections { get; } = [];

        public Task PublishAsync<T>(string type, T data, RaindropServer.Events.EventAudience? audience = null) =>
            Task.CompletedTask;

        public Task PublishPerRecipientAsync<T>(string type, T data, RaindropServer.Events.EventProjection<T> project)
            where T : class
        {
            Projections.Add(project);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task The_server_offers_the_layout_calls()
    {
        await using var server = await GrpcServer.StartAsync();
        Assert.NotNull(server.Services.GetService<ChannelLayoutService>());
    }

    [Theory]
    [InlineData("SetChannelTopic")]
    [InlineData("ArrangeChannels")]
    [InlineData("CreateCategory")]
    [InlineData("RenameCategory")]
    [InlineData("DeleteCategory")]
    public void Arranging_is_limited_like_other_changes(string method) =>
        Assert.Equal(RaindropServer.Security.RateLimitOptions.ChangesPolicy,
            RaindropServer.Grpc.RateLimitPolicies.For($"/raindrop.v1.ChannelService/{method}"));
}
