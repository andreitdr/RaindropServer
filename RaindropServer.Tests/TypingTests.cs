using Grpc.Core;
using RaindropServer.Channels;
using RaindropServer.Channels.Text;
using RaindropServer.Roles;
using RaindropServer.Users;
using Proto = RaindropServer.Grpc.Protocol;

namespace RaindropServer.Tests;

/// <summary>Saying that somebody is writing: who hears it, how often, and that it is nothing more than that.</summary>
public class TypingTests
{
    private const Permission Member = Permission.ViewChannel | Permission.SendMessages;

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed record Setup(
        TypingService Typing, FixedPermissions Permissions, RecordingPublisher Events, ManualClock Clock,
        ChannelRecord Text, ChannelRecord Voice);

    private static async Task<Setup> CreateAsync()
    {
        var (driver, options) = await TestDatabases.OpenAsync("sqlite");
        var channels = driver.CreateChannelStore(options);
        var permissions = new FixedPermissions();
        var events = new RecordingPublisher();
        var clock = new ManualClock();
        return new Setup(
            new TypingService(new ChannelService(channels, permissions, [], events), events, clock),
            permissions, events, clock,
            await Sessions.ChannelAsync(channels, Guid.NewGuid()),
            await Sessions.ChannelAsync(channels, Guid.NewGuid(), ChannelType.Voice));
    }

    private static UserSession MemberOf(Setup setup, Permission granted = Member)
    {
        var session = Sessions.For(Guid.NewGuid());
        setup.Permissions.Granted[session.UserId] = granted;
        return session;
    }

    private static async Task<string> CodeOf(Func<Task> call) =>
        (await Assert.ThrowsAsync<ApiException>(call)).Code;

    [Fact]
    public async Task Everybody_else_who_sees_the_channel_hears_it()
    {
        var setup = await CreateAsync();
        var (alice, bob) = (MemberOf(setup), MemberOf(setup, Permission.ViewChannel));
        var outsider = MemberOf(setup, Permission.None);

        await setup.Typing.NotifyAsync(alice, setup.Text.ChannelId, default);

        var (type, data, audience) = Assert.Single(setup.Events.Published);
        Assert.Equal(TypingService.Typing, type);
        Assert.Equal(new TypingEvent(setup.Text.ChannelId, alice.UserId), data);
        Assert.True(await audience!(bob.UserId, default));
        Assert.False(await audience(alice.UserId, default));
        Assert.False(await audience(outsider.UserId, default));
    }

    [Fact]
    public async Task It_takes_being_able_to_post_there()
    {
        var setup = await CreateAsync();
        var channel = setup.Text.ChannelId;

        Assert.Equal("missing_permission", await CodeOf(() =>
            setup.Typing.NotifyAsync(MemberOf(setup, Permission.ViewChannel), channel, default)));
        Assert.Equal("channel_not_found", await CodeOf(() =>
            setup.Typing.NotifyAsync(MemberOf(setup, Permission.None), channel, default)));
        Assert.Equal("channel_not_found", await CodeOf(() =>
            setup.Typing.NotifyAsync(MemberOf(setup), Guid.Empty, default)));
        Assert.Equal("wrong_channel_type", await CodeOf(() =>
            setup.Typing.NotifyAsync(MemberOf(setup), setup.Voice.ChannelId, default)));
        Assert.Empty(setup.Events.Published);
    }

    [Fact]
    public async Task Saying_it_too_often_is_ignored_whoever_else_is_writing()
    {
        var setup = await CreateAsync();
        var (alice, bob) = (MemberOf(setup), MemberOf(setup));
        var channel = setup.Text.ChannelId;

        await setup.Typing.NotifyAsync(alice, channel, default);
        await setup.Typing.NotifyAsync(alice, channel, default);
        await setup.Typing.NotifyAsync(bob, channel, default);
        Assert.Equal(2, setup.Events.Published.Count);

        setup.Clock.Now += TypingService.Interval;
        await setup.Typing.NotifyAsync(alice, channel, default);
        Assert.Equal(3, setup.Events.Published.Count);
    }

    [Fact]
    public async Task It_arrives_on_the_others_streams()
    {
        await using var server = await GrpcServer.StartAsync();
        var (alice, aliceId) = await server.RegisterAsync();
        var (bob, _) = await server.RegisterAsync();
        var channel = (await new Proto.ChannelService.ChannelServiceClient(server.Channel).CreateChannelAsync(
            new Proto.CreateChannelRequest { Type = "text", Name = "general" }, GrpcServer.As(alice))).Channel.ChannelId;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stream = new Proto.EventService.EventServiceClient(server.Channel).Connect(GrpcServer.As(bob));
        Assert.True(await stream.ResponseStream.MoveNext(timeout.Token));

        await new Proto.TextChannelService.TextChannelServiceClient(server.Channel).NotifyTypingAsync(
            new Proto.NotifyTypingRequest { ChannelId = channel }, GrpcServer.As(alice));

        while (await stream.ResponseStream.MoveNext(timeout.Token))
        {
            if (stream.ResponseStream.Current.Event.Typing is not { } typing)
                continue;

            Assert.Equal((channel, aliceId), (typing.ChannelId, typing.UserId));
            return;
        }

        Assert.Fail("Nothing said that anybody was typing.");
    }
}
