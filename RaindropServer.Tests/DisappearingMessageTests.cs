using System.Security.Cryptography;
using Grpc.Core;
using RaindropServer.Attachments;
using RaindropServer.Channels;
using RaindropServer.Channels.Text;
using RaindropServer.E2ee;
using RaindropServer.Roles;
using RaindropServer.Users;
using Proto = RaindropServer.Grpc.Protocol;

namespace RaindropServer.Tests;

/// <summary>What disappearing messages keep, on every database under test.</summary>
public class DisappearingMessageStoreTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static TextMessageRecord Encrypted(Guid channelId, int second, DateTime? expires) => new()
    {
        MessageId = Guid.NewGuid(),
        ChannelId = channelId,
        AuthorId = Guid.NewGuid(),
        SenderDeviceId = Guid.NewGuid(),
        Epoch = 1,
        Ciphertext = [1, 2, 3],
        SentAtUtc = Start.AddSeconds(second),
        ExpiresAtUtc = expires
    };

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task Expired_messages_are_found_soonest_first_and_removed_outright(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var store = driver.CreateTextMessageStore(options);
        var channel = Guid.NewGuid();
        var soon = Encrypted(channel, 1, Start.AddMinutes(1));
        var sooner = Encrypted(channel, 2, Start.AddSeconds(30));
        var later = Encrypted(channel, 3, Start.AddDays(1));
        var forever = Encrypted(channel, 4, null);
        foreach (var message in new[] { soon, sooner, later, forever })
            await store.InsertAsync(message, default);

        Assert.Equal(Start.AddDays(1), (await store.FindByIdAsync(later.MessageId, default))!.ExpiresAtUtc);
        Assert.Null((await store.FindByIdAsync(forever.MessageId, default))!.ExpiresAtUtc);

        var expired = await store.FindExpiredAsync(Start.AddMinutes(1), 10, default);
        Assert.Equal([sooner.MessageId, soon.MessageId], expired.Select(m => m.MessageId));
        Assert.Single(await store.FindExpiredAsync(Start.AddMinutes(1), 1, default));

        Assert.Equal(2, await store.RemoveAsync([sooner.MessageId, soon.MessageId], default));
        Assert.Null(await store.FindByIdAsync(soon.MessageId, default));
        Assert.Equal([forever.MessageId, later.MessageId],
            (await store.ReadHistoryAsync(channel, null, 10, default)).Select(m => m.MessageId));
        Assert.Empty(await store.FindExpiredAsync(Start.AddMinutes(1), 10, default));
    }

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task A_channel_keeps_its_timer_and_an_update_its_expiry(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var channels = driver.CreateChannelStore(options);
        var channel = await Sessions.ChannelAsync(channels, Guid.NewGuid());
        Assert.Null(channel.DisappearAfterSeconds);

        Assert.True(await channels.SetDisappearAfterAsync(channel.ChannelId, 86_400, default));
        Assert.Equal(86_400, (await channels.FindByIdAsync(channel.ChannelId, default))!.DisappearAfterSeconds);
        Assert.True(await channels.SetDisappearAfterAsync(channel.ChannelId, null, default));
        Assert.Null((await channels.FindByIdAsync(channel.ChannelId, default))!.DisappearAfterSeconds);
        Assert.False(await channels.SetDisappearAfterAsync(Guid.NewGuid(), 86_400, default));

        var updates = driver.CreateMessageUpdateStore(options);
        var update = new MessageUpdateRecord(Guid.NewGuid(), Guid.NewGuid(), channel.ChannelId, Guid.NewGuid(),
            Guid.NewGuid(), 1, [9], Start, Start.AddDays(1));
        await updates.InsertAsync(update, default);
        Assert.Equal(Start.AddDays(1), (await updates.FindAsync(update.UpdateId, default))!.ExpiresAtUtc);
    }
}

/// <summary>
/// Disappearing messages: who sets the timer, what it stamps on messages and their updates, that plaintext
/// cannot disappear, and that the sweep leaves nothing behind.
/// </summary>
public class DisappearingMessageServiceTests
{
    private const Permission Member = Permission.ViewChannel | Permission.SendMessages;
    private const Permission Moderator = Member | Permission.ManageMessages;
    private static readonly DateTime Start = new(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(Start);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed record Setup(
        TextChannelService Text,
        MessageUpdateService Updates,
        MessagePinService Pins,
        DisappearingMessageService Disappearing,
        DisappearingMessageSweeper Sweeper,
        ITextMessageStore Messages,
        IMessageUpdateStore UpdateStore,
        IAttachmentStore Attachments,
        IChannelStore Channels,
        FixedPermissions Permissions,
        RecordingPublisher Events,
        ChannelRecord Channel,
        Clock Time,
        ChannelOptions Options);

    private static async Task<Setup> CreateAsync()
    {
        var (driver, options) = await TestDatabases.OpenAsync("sqlite");
        var channels = driver.CreateChannelStore(options);
        var messages = driver.CreateTextMessageStore(options);
        var updates = driver.CreateMessageUpdateStore(options);
        var pins = driver.CreateMessagePinStore(options);
        var attachments = driver.CreateAttachmentStore(options);
        var groups = driver.CreateMlsGroupStore(options);
        var permissions = new FixedPermissions();
        var events = new RecordingPublisher();
        var time = new Clock();
        var channelOptions = new ChannelOptions { AllowPlaintextMessages = true };
        IMessageDeletionListener[] listeners =
        [
            new ArchivingMessageDeletionListener(driver.CreateDeletedMessageStore(options)),
            new MessageUpdateDeletionListener(updates),
            new MessagePinDeletionListener(pins, permissions, events),
            new AttachmentDeletionListener(attachments)
        ];
        var module = new TextChannelModule(messages, listeners);
        var channelService = new ChannelService(channels, permissions, [module], events);
        var channel = await Sessions.ChannelAsync(channels, Guid.NewGuid());
        await groups.TryCreateAsync(new MlsGroupRecord(channel.ChannelId, 5, null, 5, DateTime.UtcNow), default);

        var text = new TextChannelService(channelService, messages, groups, channelOptions, events, listeners,
            time: time, updates: updates);
        return new Setup(
            text,
            new MessageUpdateService(channelService, messages, updates, groups, channelOptions, events, time),
            new MessagePinService(channelService, messages, pins, text, events, time),
            new DisappearingMessageService(channelService, channels),
            new DisappearingMessageSweeper(messages, channels, listeners, time),
            messages, updates, attachments, channels, permissions, events, channel, time, channelOptions);
    }

    private static UserSession MemberOf(Setup setup, Permission granted = Member)
    {
        var session = Sessions.For(Guid.NewGuid(), Guid.NewGuid());
        setup.Permissions.Granted[session.UserId] = granted;
        return session;
    }

    private static byte[] Encrypted(Setup setup) =>
        [.. Mls.Application(setup.Channel.ChannelId, 0, 5), .. RandomNumberGenerator.GetBytes(16)];

    private static Task<ChannelMessage> SayAsync(Setup setup, UserSession author) =>
        setup.Text.SendEncryptedAsync(author,
            new SendEncryptedMessageRequest(setup.Channel.ChannelId, Encrypted(setup)), default);

    private static async Task<string> CodeOf(Func<Task> call) =>
        (await Assert.ThrowsAsync<ApiException>(call)).Code;

    [Fact]
    public async Task A_moderator_sets_the_timer_to_a_day_a_week_or_four_weeks_and_everyone_hears()
    {
        var setup = await CreateAsync();
        var member = MemberOf(setup);
        var moderator = MemberOf(setup, Moderator);
        var channelId = setup.Channel.ChannelId;

        Assert.Equal("missing_permission",
            await CodeOf(() => setup.Disappearing.SetAsync(member, channelId, 86_400, default)));
        Assert.Equal("invalid_disappearing_time",
            await CodeOf(() => setup.Disappearing.SetAsync(moderator, channelId, 3_600, default)));

        var set = await setup.Disappearing.SetAsync(moderator, channelId, 604_800, default);
        Assert.Equal(604_800, set.DisappearAfterSeconds);
        var (type, data, _) = setup.Events.Published.Last();
        Assert.Equal(ChannelLayoutService.ChannelUpdated, type);
        Assert.Equal(604_800, Assert.IsType<ChannelSummary>(data).DisappearAfterSeconds);

        Assert.Null((await setup.Disappearing.SetAsync(moderator, channelId, 0, default)).DisappearAfterSeconds);
    }

    [Fact]
    public async Task Either_member_of_a_direct_channel_sets_its_timer_and_nobody_else_can()
    {
        var setup = await CreateAsync();
        var (alice, bob) = (MemberOf(setup), MemberOf(setup));
        var name = $"@dm:{Guid.NewGuid():N}";
        var direct = new ChannelRecord
        {
            ChannelId = Guid.NewGuid(),
            Type = ChannelType.Text,
            Name = name,
            NameNormalized = name,
            CreatedBy = alice.UserId,
            CreatedAtUtc = DateTime.UtcNow,
            DirectA = alice.UserId,
            DirectB = bob.UserId
        };
        await setup.Channels.InsertAsync(direct, default);
        // The resolver here grants by member; the real one gives a direct channel's members only
        // view_channel and send_messages, never manage_messages.
        Assert.Equal(86_400,
            (await setup.Disappearing.SetAsync(bob, direct.ChannelId, 86_400, default)).DisappearAfterSeconds);

        var outsider = MemberOf(setup, Permission.None);
        Assert.Equal("channel_not_found",
            await CodeOf(() => setup.Disappearing.SetAsync(outsider, direct.ChannelId, 0, default)));
    }

    [Fact]
    public async Task Messages_sent_after_the_timer_carry_their_time_and_their_updates_go_with_them()
    {
        var setup = await CreateAsync();
        var author = MemberOf(setup, Moderator);
        var before = await SayAsync(setup, author);
        Assert.Null(before.ExpiresAtUtc);

        await setup.Disappearing.SetAsync(author, setup.Channel.ChannelId, 86_400, default);
        var after = await SayAsync(setup, author);
        Assert.Equal(Start.AddDays(1), after.ExpiresAtUtc);

        var update = await setup.Updates.SendAsync(author,
            new SendMessageUpdateRequest(after.MessageId, Encrypted(setup)), default);
        Assert.Equal(after.ExpiresAtUtc, update.ExpiresAtUtc);

        // Plaintext could not disappear: deleted plaintext is archived for the server's owner.
        Assert.Equal("encryption_required", await CodeOf(() => setup.Text.SendAsync(author,
            new SendMessageRequest(setup.Channel.ChannelId, "hello"), default)));
    }

    [Fact]
    public async Task The_sweep_removes_what_is_due_with_its_updates_pin_and_files_and_leaves_the_rest()
    {
        var setup = await CreateAsync();
        var author = MemberOf(setup, Moderator);
        var stays = await SayAsync(setup, author);
        await setup.Disappearing.SetAsync(author, setup.Channel.ChannelId, 86_400, default);
        var goes = await SayAsync(setup, author);
        var deletedFirst = await SayAsync(setup, author);
        await setup.Updates.SendAsync(author, new SendMessageUpdateRequest(goes.MessageId, Encrypted(setup)), default);
        await setup.Pins.PinAsync(author, goes.MessageId, default);
        await setup.Text.DeleteAsync(author, new DeleteMessageRequest(deletedFirst.MessageId), default);

        setup.Time.Now = setup.Time.Now.AddHours(23);
        Assert.Equal(0, await setup.Sweeper.SweepAsync(default));

        setup.Time.Now = setup.Time.Now.AddHours(1);
        Assert.Equal(2, await setup.Sweeper.SweepAsync(default));

        Assert.Null(await setup.Messages.FindByIdAsync(goes.MessageId, default));
        Assert.Null(await setup.Messages.FindByIdAsync(deletedFirst.MessageId, default));
        Assert.NotNull(await setup.Messages.FindByIdAsync(stays.MessageId, default));
        Assert.Empty(await setup.UpdateStore.ListForMessagesAsync([goes.MessageId], default));
        Assert.Empty(Assert.IsType<PinsEvent>(
            setup.Events.Published.Last(e => e.Type == MessagePinService.PinsUpdated).Data).Pins);
        Assert.Equal(0, await setup.Sweeper.SweepAsync(default));
    }
}

/// <summary>Disappearing messages over gRPC: the call, the channel's timer and a message's time.</summary>
public class DisappearingMessageGrpcTests
{
    [Fact]
    public async Task The_owner_sets_a_timer_that_the_channel_list_shows()
    {
        await using var server = await GrpcServer.StartAsync();
        var (owner, _) = await server.RegisterAsync();
        var (member, _) = await server.RegisterAsync();
        var channels = new Proto.ChannelService.ChannelServiceClient(server.Channel);
        var created = await channels.CreateChannelAsync(
            new Proto.CreateChannelRequest { Type = "text", Name = "fleeting" }, GrpcServer.As(owner));
        var channelId = created.Channel.ChannelId;

        var refused = await Assert.ThrowsAsync<RpcException>(() => channels.SetDisappearingMessagesAsync(
            new Proto.SetDisappearingMessagesRequest { ChannelId = channelId, Seconds = 86_400 },
            GrpcServer.As(member)).ResponseAsync);
        Assert.Equal("missing_permission", GrpcTests.ReasonOf(refused));

        var invalid = await Assert.ThrowsAsync<RpcException>(() => channels.SetDisappearingMessagesAsync(
            new Proto.SetDisappearingMessagesRequest { ChannelId = channelId, Seconds = 60 },
            GrpcServer.As(owner)).ResponseAsync);
        Assert.Equal("invalid_disappearing_time", GrpcTests.ReasonOf(invalid));

        var set = await channels.SetDisappearingMessagesAsync(
            new Proto.SetDisappearingMessagesRequest { ChannelId = channelId, Seconds = 604_800 }, GrpcServer.As(owner));
        Assert.Equal(604_800u, set.Channel.DisappearAfterSeconds);

        var listed = await channels.ListChannelsAsync(new Proto.ListChannelsRequest(), GrpcServer.As(member));
        Assert.Equal(604_800u, listed.Channels.Single(c => c.ChannelId == channelId).DisappearAfterSeconds);

        var cleared = await channels.SetDisappearingMessagesAsync(
            new Proto.SetDisappearingMessagesRequest { ChannelId = channelId }, GrpcServer.As(owner));
        Assert.False(cleared.Channel.HasDisappearAfterSeconds);
    }
}
