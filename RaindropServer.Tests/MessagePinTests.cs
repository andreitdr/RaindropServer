using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using RaindropServer.Channels;
using RaindropServer.Channels.Text;
using RaindropServer.E2ee;
using RaindropServer.Events;
using RaindropServer.Roles;
using RaindropServer.Users;

namespace RaindropServer.Tests;

/// <summary>Where pins are kept, on every database under test.</summary>
public class MessagePinStoreTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static MessagePinRecord Pin(Guid channelId, int second, Guid? messageId = null) =>
        new(messageId ?? Guid.NewGuid(), channelId, Guid.NewGuid(), Start.AddSeconds(second));

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task Pins_are_kept_once_up_to_the_limit_newest_first(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var store = driver.CreateMessagePinStore(options);
        var channel = Guid.NewGuid();
        var first = Pin(channel, 1);
        var second = Pin(channel, 2);

        Assert.Equal(first, await store.PinAsync(first, 2, default));
        Assert.Equal(second, await store.PinAsync(second, 2, default));
        // Already pinned: the pin it has stands.
        Assert.Equal(first, await store.PinAsync(first with { PinnedAtUtc = Start.AddSeconds(9) }, 2, default));
        // No room left.
        Assert.Null(await store.PinAsync(Pin(channel, 3), 2, default));
        // Another channel has its own room.
        Assert.NotNull(await store.PinAsync(Pin(Guid.NewGuid(), 3), 2, default));

        Assert.Equal([second, first], await store.ListAsync(channel, default));

        Assert.True(await store.UnpinAsync(first.MessageId, default));
        Assert.False(await store.UnpinAsync(first.MessageId, default));
        Assert.NotNull(await store.PinAsync(Pin(channel, 4), 2, default));

        await store.DeleteForChannelAsync(channel, default);
        Assert.Empty(await store.ListAsync(channel, default));
    }
}

/// <summary>Pinning messages: who may, how many, who hears, and what goes when a message does.</summary>
public class MessagePinServiceTests
{
    private const Permission Member = Permission.ViewChannel | Permission.SendMessages;
    private const Permission Moderator = Member | Permission.ManageMessages;

    private sealed record Setup(
        TextChannelService Text,
        MessagePinService Pins,
        IMessagePinStore Store,
        FixedPermissions Permissions,
        RecordingPublisher Events,
        ChannelRecord Channel,
        TextChannelModule Module,
        IChannelStore Channels,
        ITextMessageStore Messages);

    private static async Task<Setup> CreateAsync()
    {
        var (driver, options) = await TestDatabases.OpenAsync("sqlite");
        var channels = driver.CreateChannelStore(options);
        var messages = driver.CreateTextMessageStore(options);
        var updates = driver.CreateMessageUpdateStore(options);
        var pins = driver.CreateMessagePinStore(options);
        var groups = driver.CreateMlsGroupStore(options);
        var permissions = new FixedPermissions();
        var events = new RecordingPublisher();
        var channelOptions = new ChannelOptions();
        IMessageDeletionListener[] listeners =
            [new MessageUpdateDeletionListener(updates), new MessagePinDeletionListener(pins, permissions, events)];
        var module = new TextChannelModule(messages, listeners);
        var channelService = new ChannelService(channels, permissions, [module], events);
        var channel = await Sessions.ChannelAsync(channels, Guid.NewGuid());
        await groups.TryCreateAsync(new MlsGroupRecord(channel.ChannelId, 5, null, 5, DateTime.UtcNow), default);

        var text = new TextChannelService(channelService, messages, groups, channelOptions, events, listeners,
            updates: updates);
        return new Setup(text, new MessagePinService(channelService, messages, pins, text, events), pins,
            permissions, events, channel, module, channels, messages);
    }

    private static UserSession MemberOf(Setup setup, Permission granted = Member)
    {
        var session = Sessions.For(Guid.NewGuid(), Guid.NewGuid());
        setup.Permissions.Granted[session.UserId] = granted;
        return session;
    }

    private static Task<ChannelMessage> SayAsync(Setup setup, UserSession author)
    {
        var message = Mls.Application(setup.Channel.ChannelId, 0, 5);
        return setup.Text.SendEncryptedAsync(author, new SendEncryptedMessageRequest(setup.Channel.ChannelId,
            [.. message, .. RandomNumberGenerator.GetBytes(16)]), default);
    }

    private static async Task<string> CodeOf(Func<Task> call) =>
        (await Assert.ThrowsAsync<ApiException>(call)).Code;

    private static PinsEvent LastPins(Setup setup) =>
        Assert.IsType<PinsEvent>(setup.Events.Published.Last(e => e.Type == MessagePinService.PinsUpdated).Data);

    [Fact]
    public async Task A_moderator_pins_and_everyone_who_sees_the_channel_hears_and_lists_it()
    {
        var setup = await CreateAsync();
        var (mod, alice) = (MemberOf(setup, Moderator), MemberOf(setup));
        var outsider = MemberOf(setup, Permission.None);
        var older = await SayAsync(setup, alice);
        var newer = await SayAsync(setup, alice);

        var pin = await setup.Pins.PinAsync(mod, older.MessageId, default);
        Assert.Equal((older.MessageId, setup.Channel.ChannelId, mod.UserId), (pin.MessageId, pin.ChannelId, pin.PinnedBy));
        await setup.Pins.PinAsync(mod, newer.MessageId, default);
        // Again: nothing changes.
        Assert.Equal(pin, await setup.Pins.PinAsync(mod, older.MessageId, default));

        var (_, data, audience) = setup.Events.Published.Last(e => e.Type == MessagePinService.PinsUpdated);
        Assert.Equal([newer.MessageId, older.MessageId], Assert.IsType<PinsEvent>(data).Pins.Select(p => p.MessageId));
        Assert.True(await audience!(alice.UserId, default));
        Assert.False(await audience(outsider.UserId, default));

        var listed = await setup.Pins.ListAsync(alice, setup.Channel.ChannelId, default);
        Assert.Equal([newer.MessageId, older.MessageId], listed.Select(p => p.Message.MessageId));
        Assert.NotNull(listed[0].Message.Ciphertext);
        Assert.Equal(listed[0].Pin.MessageId, listed[0].Message.MessageId);

        Assert.True(await setup.Pins.UnpinAsync(mod, older.MessageId, default));
        Assert.False(await setup.Pins.UnpinAsync(mod, older.MessageId, default));
        Assert.Equal([newer.MessageId], LastPins(setup).Pins.Select(p => p.MessageId));
    }

    [Fact]
    public async Task The_owner_deletes_a_message_from_outside_any_account_but_never_a_direct_one()
    {
        var setup = await CreateAsync();
        var (mod, alice) = (MemberOf(setup, Moderator), MemberOf(setup));
        var message = await SayAsync(setup, alice);
        await setup.Pins.PinAsync(mod, message.MessageId, default);

        var deleted = await setup.Text.DeleteFromConsoleAsync(message.MessageId, default);
        Assert.True(deleted.Deleted);
        Assert.Null(deleted.DeletedBy);
        Assert.Null(deleted.Ciphertext);

        // The listeners ran, and those who see the channel heard, exactly as when a member deletes it.
        Assert.Empty(LastPins(setup).Pins);
        var (_, data, audience) = Assert.Single(setup.Events.Published, e => e.Type == ServerEventTypes.MessageDeleted);
        Assert.Equal(message.MessageId, Assert.IsType<ChannelMessage>(data).MessageId);
        Assert.True(await audience!(alice.UserId, default));

        // Again: already gone, and nothing more is said.
        Assert.True((await setup.Text.DeleteFromConsoleAsync(message.MessageId, default)).Deleted);
        Assert.Single(setup.Events.Published, e => e.Type == ServerEventTypes.MessageDeleted);

        Assert.Equal("message_not_found", await CodeOf(() => setup.Text.DeleteFromConsoleAsync(Guid.NewGuid(), default)));

        var name = $"dm{Guid.NewGuid():N}";
        var direct = new ChannelRecord
        {
            ChannelId = Guid.NewGuid(), Name = name, NameNormalized = name, Type = ChannelType.Text,
            CreatedBy = alice.UserId, CreatedAtUtc = DateTime.UtcNow, DirectA = alice.UserId, DirectB = mod.UserId
        };
        await setup.Channels.InsertAsync(direct, default);
        var secret = new TextMessageRecord
        {
            MessageId = Guid.NewGuid(), ChannelId = direct.ChannelId, AuthorId = alice.UserId,
            SentAtUtc = DateTime.UtcNow, Ciphertext = [1, 2, 3], Epoch = 5, SenderDeviceId = Guid.NewGuid()
        };
        await setup.Messages.InsertAsync(secret, default);
        Assert.Equal("missing_permission", await CodeOf(() => setup.Text.DeleteFromConsoleAsync(secret.MessageId, default)));
        Assert.False((await setup.Messages.FindByIdAsync(secret.MessageId, default))!.IsDeleted);
    }

    [Fact]
    public async Task Pinning_needs_manage_messages_and_a_message_the_caller_can_see()
    {
        var setup = await CreateAsync();
        var alice = MemberOf(setup);
        var message = await SayAsync(setup, alice);

        Assert.Equal("missing_permission", await CodeOf(() => setup.Pins.PinAsync(alice, message.MessageId, default)));
        Assert.Equal("missing_permission", await CodeOf(() => setup.Pins.UnpinAsync(alice, message.MessageId, default)));
        Assert.Equal("channel_not_found", await CodeOf(() =>
            setup.Pins.PinAsync(MemberOf(setup, Permission.ManageMessages), message.MessageId, default)));
        Assert.Equal("channel_not_found", await CodeOf(() =>
            setup.Pins.ListAsync(MemberOf(setup, Permission.None), setup.Channel.ChannelId, default)));
        var mod = MemberOf(setup, Moderator);
        Assert.Equal("message_not_found", await CodeOf(() => setup.Pins.PinAsync(mod, Guid.NewGuid(), default)));
        Assert.Equal("message_not_found", await CodeOf(() => setup.Pins.PinAsync(mod, Guid.Empty, default)));
        Assert.DoesNotContain(setup.Events.Published, e => e.Type == MessagePinService.PinsUpdated);
    }

    [Fact]
    public async Task A_channel_holds_only_so_many_pins()
    {
        var setup = await CreateAsync();
        var mod = MemberOf(setup, Moderator);
        for (var i = 0; i < MessagePinService.MaximumPerChannel; i++)
            await setup.Pins.PinAsync(mod, (await SayAsync(setup, mod)).MessageId, default);

        var one = await SayAsync(setup, mod);
        Assert.Equal("too_many_pins", await CodeOf(() => setup.Pins.PinAsync(mod, one.MessageId, default)));
    }

    [Fact]
    public async Task A_deleted_message_is_unpinned_and_cannot_be_pinned_again()
    {
        var setup = await CreateAsync();
        var (mod, alice) = (MemberOf(setup, Moderator), MemberOf(setup));
        var message = await SayAsync(setup, alice);
        await setup.Pins.PinAsync(mod, message.MessageId, default);

        await setup.Text.DeleteAsync(alice, new DeleteMessageRequest(message.MessageId), default);

        Assert.Empty(await setup.Store.ListAsync(setup.Channel.ChannelId, default));
        Assert.Empty(LastPins(setup).Pins);
        Assert.Equal("message_not_found", await CodeOf(() => setup.Pins.PinAsync(mod, message.MessageId, default)));
    }

    [Fact]
    public async Task A_deleted_channel_takes_its_pins()
    {
        var setup = await CreateAsync();
        var mod = MemberOf(setup, Moderator | Permission.DeleteChannels);
        await setup.Pins.PinAsync(mod, (await SayAsync(setup, mod)).MessageId, default);

        await setup.Module.DeleteContentsAsync(new ChannelDeletion(setup.Channel, mod.UserId, DateTime.UtcNow), default);

        Assert.Empty(await setup.Store.ListAsync(setup.Channel.ChannelId, default));
    }

    [Fact]
    public async Task The_server_offers_pins()
    {
        await using var server = await GrpcServer.StartAsync();
        Assert.NotNull(server.Services.GetService<MessagePinService>());
        Assert.Contains(server.Services.GetServices<IMessageDeletionListener>(), l => l is MessagePinDeletionListener);
    }

    [Theory]
    [InlineData("PinMessage")]
    [InlineData("UnpinMessage")]
    public void Pinning_is_limited_like_posting(string method) =>
        Assert.Equal(RaindropServer.Security.RateLimitOptions.MessagesPolicy,
            RaindropServer.Grpc.RateLimitPolicies.For($"/raindrop.v1.TextChannelService/{method}"));
}
