using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf.WellKnownTypes;
using Google.Rpc;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using RaindropServer.Notifications;
using RaindropServer.Users;
using Proto = RaindropServer.Grpc.Protocol;

namespace RaindropServer.Tests;

/// <summary>
/// Read markers, mutes, hidden streams, history around a message and phone pushes, over the wire
/// where they have a wire shape and through the dispatcher where they do not.
/// </summary>
public class NotificationTests
{
    private static Task<GrpcServer> StartAsync(IPushGateway? gateway = null, bool enabled = true) =>
        GrpcServer.StartAsync(
            channels: options => options.AllowPlaintextMessages = true,
            notifications: options =>
            {
                options.Enabled = enabled;
                options.PushGatewayUrl = new Uri("https://push.test/");
            },
            pushGateway: gateway);

    private static string ReasonOf(RpcException exception) =>
        exception.GetRpcStatus()!.GetDetail<ErrorInfo>()!.Reason;

    private sealed record Clients(
        Proto.NotificationService.NotificationServiceClient Notifications,
        Proto.TextChannelService.TextChannelServiceClient Text,
        Proto.ChannelService.ChannelServiceClient Channels,
        Proto.EventService.EventServiceClient Events,
        Proto.MemberService.MemberServiceClient Members)
    {
        public static Clients Of(GrpcServer server) => new(
            new(server.Channel), new(server.Channel), new(server.Channel), new(server.Channel), new(server.Channel));
    }

    private static async Task<string> ChannelAsync(Clients clients, string token, string name = "general") =>
        (await clients.Channels.CreateChannelAsync(
            new Proto.CreateChannelRequest { Type = "text", Name = name }, GrpcServer.As(token))).Channel.ChannelId;

    private static async Task<Proto.ChannelMessage> SayAsync(Clients clients, string token, string channelId, string text) =>
        (await clients.Text.SendMessageAsync(
            new Proto.SendMessageRequest { ChannelId = channelId, Content = text }, GrpcServer.As(token))).Message;

    private static async Task<Proto.ChannelNotificationState> StateAsync(Clients clients, string token, string channelId) =>
        (await clients.Notifications.GetNotificationStateAsync(new Proto.GetNotificationStateRequest(), GrpcServer.As(token)))
        .Channels.Single(channel => channel.ChannelId == channelId);

    private static int Compare(Proto.MessagePosition left, Proto.MessagePosition right)
    {
        var byTime = left.SentAt.ToDateTime().CompareTo(right.SentAt.ToDateTime());
        return byTime != 0 ? byTime : string.CompareOrdinal(left.MessageId, right.MessageId);
    }

    private static bool Unread(Proto.ChannelNotificationState state) =>
        state.Latest is not null && Compare(state.Latest, state.ReadUpTo) > 0;

    private static async Task<Proto.ServerEvent> NextAsync(
        AsyncDuplexStreamingCall<Proto.ConnectRequest, Proto.ConnectResponse> stream,
        Proto.ServerEvent.EventOneofCase wanted,
        Action<Proto.ServerEvent>? passing = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        while (await stream.ResponseStream.MoveNext(timeout.Token))
        {
            var next = stream.ResponseStream.Current.Event;
            if (next.EventCase == wanted)
                return next;
            passing?.Invoke(next);
        }

        throw new Xunit.Sdk.XunitException($"The stream ended without {wanted}.");
    }

    // ── Read markers ─────────────────────────────────────────────────────────

    [Fact]
    public async Task A_channel_is_unread_after_somebody_else_writes_and_a_marker_never_moves_back()
    {
        await using var server = await StartAsync();
        var clients = Clients.Of(server);
        var (alice, _) = await server.RegisterAsync();
        var (bob, _) = await server.RegisterAsync();
        var channel = await ChannelAsync(clients, alice);

        // Nothing written since Bob arrived: nothing to read.
        var fresh = await StateAsync(clients, bob, channel);
        Assert.Null(fresh.Latest);
        Assert.False(Unread(fresh));

        var first = await SayAsync(clients, alice, channel, "one");
        var second = await SayAsync(clients, alice, channel, "two");

        var unread = await StateAsync(clients, bob, channel);
        Assert.True(Unread(unread));
        Assert.Equal(second.MessageId, unread.Latest.MessageId);

        var marked = await clients.Notifications.MarkChannelReadAsync(
            new Proto.MarkChannelReadRequest { ChannelId = channel, MessageId = second.MessageId }, GrpcServer.As(bob));
        Assert.Equal(second.MessageId, marked.Marker.ReadUpTo.MessageId);
        Assert.False(Unread(await StateAsync(clients, bob, channel)));

        // Marking an older message leaves the marker where it is.
        var back = await clients.Notifications.MarkChannelReadAsync(
            new Proto.MarkChannelReadRequest { ChannelId = channel, MessageId = first.MessageId }, GrpcServer.As(bob));
        Assert.Equal(second.MessageId, back.Marker.ReadUpTo.MessageId);
    }

    [Fact]
    public async Task Writing_reads_the_channel_for_the_author_and_their_own_messages_never_make_it_unread()
    {
        await using var server = await StartAsync();
        var clients = Clients.Of(server);
        var (alice, _) = await server.RegisterAsync();
        var (bob, _) = await server.RegisterAsync();
        var channel = await ChannelAsync(clients, alice);

        await SayAsync(clients, bob, channel, "anyone here?");
        Assert.True(Unread(await StateAsync(clients, alice, channel)));

        var reply = await SayAsync(clients, alice, channel, "yes");

        var state = await StateAsync(clients, alice, channel);
        Assert.False(Unread(state));
        Assert.Equal(reply.MessageId, state.ReadUpTo.MessageId);
    }

    [Fact]
    public async Task Marking_the_server_read_reads_every_channel()
    {
        await using var server = await StartAsync();
        var clients = Clients.Of(server);
        var (alice, _) = await server.RegisterAsync();
        var (bob, _) = await server.RegisterAsync();
        var general = await ChannelAsync(clients, alice, "general");
        var random = await ChannelAsync(clients, alice, "random");

        await SayAsync(clients, alice, general, "hello");
        await SayAsync(clients, alice, random, "hi");

        var marked = await clients.Notifications.MarkServerReadAsync(new Proto.MarkServerReadRequest(), GrpcServer.As(bob));

        Assert.Equal(2, marked.Markers.Count);
        Assert.False(Unread(await StateAsync(clients, bob, general)));
        Assert.False(Unread(await StateAsync(clients, bob, random)));
    }

    [Fact]
    public async Task Marking_a_message_elsewhere_or_a_channel_that_is_not_there_is_refused()
    {
        await using var server = await StartAsync();
        var clients = Clients.Of(server);
        var (alice, _) = await server.RegisterAsync();
        var general = await ChannelAsync(clients, alice, "general");
        var random = await ChannelAsync(clients, alice, "random");
        var message = await SayAsync(clients, alice, general, "hello");

        var elsewhere = await Assert.ThrowsAsync<RpcException>(async () =>
            await clients.Notifications.MarkChannelReadAsync(
                new Proto.MarkChannelReadRequest { ChannelId = random, MessageId = message.MessageId }, GrpcServer.As(alice)));
        Assert.Equal("message_not_found", ReasonOf(elsewhere));

        var missing = await Assert.ThrowsAsync<RpcException>(async () =>
            await clients.Notifications.MarkChannelReadAsync(
                new Proto.MarkChannelReadRequest { ChannelId = Guid.NewGuid().ToString(), MessageId = message.MessageId },
                GrpcServer.As(alice)));
        Assert.Equal("channel_not_found", ReasonOf(missing));
    }

    [Fact]
    public async Task Markers_and_mutes_reach_the_accounts_own_streams_and_nobody_elses()
    {
        await using var server = await StartAsync();
        var clients = Clients.Of(server);
        var (alice, _) = await server.RegisterAsync();
        var (bob, _) = await server.RegisterAsync();
        var channel = await ChannelAsync(clients, alice);
        var message = await SayAsync(clients, alice, channel, "hello");

        using var bobs = clients.Events.Connect(GrpcServer.As(bob));
        using var alices = clients.Events.Connect(GrpcServer.As(alice));
        await NextAsync(bobs, Proto.ServerEvent.EventOneofCase.Ready);
        await NextAsync(alices, Proto.ServerEvent.EventOneofCase.Ready);

        await clients.Notifications.MarkChannelReadAsync(
            new Proto.MarkChannelReadRequest { ChannelId = channel, MessageId = message.MessageId }, GrpcServer.As(bob));
        var read = await NextAsync(bobs, Proto.ServerEvent.EventOneofCase.ReadMarkersUpdated);
        Assert.Equal(message.MessageId, read.ReadMarkersUpdated.Markers.Single().ReadUpTo.MessageId);

        await clients.Notifications.SetMuteAsync(new Proto.SetMuteRequest
        {
            Scope = new Proto.NotificationScope { ChannelId = channel },
            Mute = new Proto.Mute()
        }, GrpcServer.As(bob));
        var muted = await NextAsync(bobs, Proto.ServerEvent.EventOneofCase.MuteUpdated);
        Assert.Equal(channel, muted.MuteUpdated.Scope.ChannelId);
        Assert.NotNull(muted.MuteUpdated.Mute);

        // Alice hears of a channel created afterwards, and of neither of Bob's changes before it.
        await ChannelAsync(clients, alice, "later");
        await NextAsync(alices, Proto.ServerEvent.EventOneofCase.ChannelCreated, passing: seen =>
            Assert.True(seen.EventCase is not Proto.ServerEvent.EventOneofCase.ReadMarkersUpdated
                and not Proto.ServerEvent.EventOneofCase.MuteUpdated));

        await bobs.RequestStream.CompleteAsync();
        await alices.RequestStream.CompleteAsync();
    }

    // ── Mutes ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_mute_is_kept_until_it_ends_or_is_lifted_and_one_already_over_is_refused()
    {
        await using var server = await StartAsync();
        var clients = Clients.Of(server);
        var (alice, _) = await server.RegisterAsync();
        var channel = await ChannelAsync(clients, alice);
        var until = DateTime.UtcNow.AddHours(1);

        await clients.Notifications.SetMuteAsync(new Proto.SetMuteRequest
        {
            Scope = new Proto.NotificationScope { ChannelId = channel },
            Mute = new Proto.Mute { Until = Timestamp.FromDateTime(until) }
        }, GrpcServer.As(alice));
        await clients.Notifications.SetMuteAsync(new Proto.SetMuteRequest
        {
            Scope = new Proto.NotificationScope { Server = new Proto.ServerScope() },
            Mute = new Proto.Mute()
        }, GrpcServer.As(alice));

        var state = await clients.Notifications.GetNotificationStateAsync(new Proto.GetNotificationStateRequest(), GrpcServer.As(alice));
        Assert.NotNull(state.ServerMute);
        Assert.Null(state.ServerMute.Until);
        var channelMute = state.Channels.Single(c => c.ChannelId == channel).Mute;
        Assert.InRange(channelMute.Until.ToDateTime(), until.AddSeconds(-1), until.AddSeconds(1));

        await clients.Notifications.SetMuteAsync(new Proto.SetMuteRequest
        {
            Scope = new Proto.NotificationScope { ChannelId = channel }
        }, GrpcServer.As(alice));
        Assert.Null((await StateAsync(clients, alice, channel)).Mute);

        var over = await Assert.ThrowsAsync<RpcException>(async () =>
            await clients.Notifications.SetMuteAsync(new Proto.SetMuteRequest
            {
                Scope = new Proto.NotificationScope { ChannelId = channel },
                Mute = new Proto.Mute { Until = Timestamp.FromDateTime(DateTime.UtcNow.AddMinutes(-1)) }
            }, GrpcServer.As(alice)));
        Assert.Equal("invalid_mute", ReasonOf(over));

        var nothing = await Assert.ThrowsAsync<RpcException>(async () =>
            await clients.Notifications.SetMuteAsync(new Proto.SetMuteRequest { Mute = new Proto.Mute() }, GrpcServer.As(alice)));
        Assert.Equal("invalid_mute", ReasonOf(nothing));
    }

    [Fact]
    public async Task Registering_a_push_target_needs_a_device()
    {
        await using var server = await StartAsync();
        var clients = Clients.Of(server);
        var (_, aliceId) = await server.RegisterAsync();
        // Every session a client can open is bound to its device; one that is not, made here directly, is
        // still refused.
        var alice = server.Services.GetRequiredService<ISessionStore>().Create(Guid.Parse(aliceId), "alice").Token;

        var refused = await Assert.ThrowsAsync<RpcException>(async () =>
            await clients.Notifications.RegisterPushTargetAsync(new Proto.RegisterPushTargetRequest
            {
                Platform = Proto.PushPlatform.Fcm,
                GatewayToken = "token",
                PayloadKey = Google.Protobuf.ByteString.CopyFrom(new byte[32]),
                Tag = "tag"
            }, GrpcServer.As(alice)));
        Assert.Equal("device_required", ReasonOf(refused));
    }

    // ── Hidden streams ───────────────────────────────────────────────────────

    [Fact]
    public async Task A_hidden_stream_keeps_its_member_offline_until_it_says_otherwise()
    {
        await using var server = await StartAsync();
        var clients = Clients.Of(server);
        var (alice, aliceId) = await server.RegisterAsync();

        async Task<Proto.Presence> PresenceAsync() =>
            (await clients.Members.ListMembersAsync(new Proto.ListMembersRequest(), GrpcServer.As(alice)))
            .Members.Single(member => member.UserId == aliceId).Presence;

        var headers = GrpcServer.As(alice);
        headers.Add("raindrop-presence", "hidden");
        using var stream = clients.Events.Connect(headers);
        await NextAsync(stream, Proto.ServerEvent.EventOneofCase.Ready);

        // It hears events like any other stream.
        await ChannelAsync(clients, alice);
        await NextAsync(stream, Proto.ServerEvent.EventOneofCase.ChannelCreated);
        Assert.Equal(Proto.Presence.Offline, await PresenceAsync());

        await stream.RequestStream.WriteAsync(new Proto.ConnectRequest { SetPresence = new Proto.SetPresence { Visible = true } });
        var online = await NextAsync(stream, Proto.ServerEvent.EventOneofCase.MemberPresence);
        Assert.Equal(Proto.Presence.Online, online.MemberPresence.Presence);

        await stream.RequestStream.WriteAsync(new Proto.ConnectRequest { SetPresence = new Proto.SetPresence { Visible = false } });
        var offline = await NextAsync(stream, Proto.ServerEvent.EventOneofCase.MemberPresence);
        Assert.Equal(Proto.Presence.Offline, offline.MemberPresence.Presence);

        await stream.RequestStream.CompleteAsync();
    }

    // ── History around a message ─────────────────────────────────────────────

    [Fact]
    public async Task History_reads_around_a_message_and_then_forward_to_the_present()
    {
        await using var server = await StartAsync();
        var clients = Clients.Of(server);
        var (alice, _) = await server.RegisterAsync();
        var channel = await ChannelAsync(clients, alice);

        var sent = new List<Proto.ChannelMessage>();
        for (var i = 1; i <= 7; i++)
            sent.Add(await SayAsync(clients, alice, channel, $"message {i}"));

        var around = await clients.Text.GetHistoryAsync(new Proto.GetHistoryRequest
        {
            ChannelId = channel, AroundMessageId = sent[3].MessageId, Limit = 5
        }, GrpcServer.As(alice));

        Assert.Equal(sent.Skip(1).Take(5).Select(m => m.MessageId), around.Messages.Select(m => m.MessageId));
        Assert.True(around.HasNextCursor);
        Assert.True(around.HasNewerCursor);

        var forward = await clients.Text.GetHistoryAsync(new Proto.GetHistoryRequest
        {
            ChannelId = channel, After = around.NewerCursor, Limit = 5
        }, GrpcServer.As(alice));
        Assert.Equal([sent[6].MessageId], forward.Messages.Select(m => m.MessageId));
        Assert.False(forward.HasNewerCursor);

        var back = await clients.Text.GetHistoryAsync(new Proto.GetHistoryRequest
        {
            ChannelId = channel, Before = around.NextCursor
        }, GrpcServer.As(alice));
        Assert.Equal([sent[0].MessageId], back.Messages.Select(m => m.MessageId));

        var both = await Assert.ThrowsAsync<RpcException>(async () =>
            await clients.Text.GetHistoryAsync(new Proto.GetHistoryRequest
            {
                ChannelId = channel, AroundMessageId = sent[3].MessageId, Before = around.NextCursor
            }, GrpcServer.As(alice)));
        Assert.Equal("invalid_payload", ReasonOf(both));
    }

    // ── Pushes ───────────────────────────────────────────────────────────────

    private sealed class RecordingGateway : IPushGateway
    {
        public List<(PushTargetRecord Target, byte[] Payload, string CollapseId, PushKind Kind)> Sent { get; } = [];

        public PushResult Answer { get; set; } = PushResult.Delivered;

        public Task<PushResult> SendAsync(
            PushTargetRecord target, byte[] payload, string collapseId, PushKind kind, CancellationToken cancellationToken)
        {
            lock (Sent) Sent.Add((target, payload, collapseId, kind));
            return Task.FromResult(Answer);
        }
    }

    /// <summary>Waits for the background dispatcher to send a push that matches.</summary>
    private static async Task<(PushTargetRecord Target, byte[] Payload, string CollapseId, PushKind Kind)> PushedAsync(
        RecordingGateway gateway, Func<(PushTargetRecord Target, byte[] Payload, string CollapseId, PushKind Kind), bool> wanted)
    {
        for (var tries = 0; tries < 200; tries++)
        {
            lock (gateway.Sent)
            {
                var found = gateway.Sent.Where(wanted).ToList();
                if (found.Count > 0)
                    return found[0];
            }

            await Task.Delay(25);
        }

        throw new Xunit.Sdk.XunitException("No such push was sent.");
    }

    private static byte[] Open(byte[] key, byte[] sealedPayload)
    {
        var plaintext = new byte[sealedPayload.Length - 28];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(sealedPayload.AsSpan(0, 12), sealedPayload.AsSpan(12, plaintext.Length),
            sealedPayload.AsSpan(12 + plaintext.Length), plaintext);
        return plaintext;
    }

    [Fact]
    public async Task A_message_is_pushed_encrypted_to_everyone_else_who_has_not_muted_it()
    {
        var gateway = new RecordingGateway();
        await using var server = await StartAsync(gateway);
        var clients = Clients.Of(server);
        var (alice, aliceId) = await server.RegisterAsync("alice");
        var (bob, bobId) = await server.RegisterAsync();
        var (_, carolId) = await server.RegisterAsync();
        var channel = await ChannelAsync(clients, alice);

        var targets = server.Services.GetRequiredService<IPushTargetStore>();
        var key = RandomNumberGenerator.GetBytes(32);
        foreach (var (user, token) in new[] { (bobId, "bob"), (aliceId, "alice"), (carolId, "carol") })
            await targets.SetAsync(new PushTargetRecord(
                Guid.Parse(user), Guid.NewGuid(), PushPlatform.Fcm, token, key, $"{token}-tag", DateTime.UtcNow), default);

        var message = await SayAsync(clients, alice, channel, "secret words");

        var push = await PushedAsync(gateway, sent => sent.Target.GatewayToken == "bob");
        await PushedAsync(gateway, sent => sent.Target.GatewayToken == "carol");
        Assert.Equal(PushKind.Message, push.Kind);
        Assert.Equal(PushDispatcher.CollapseId(key, Guid.Parse(channel)), push.CollapseId);

        var plaintext = Open(key, push.Payload);
        var json = JsonDocument.Parse(plaintext).RootElement;
        Assert.Equal("bob-tag", json.GetProperty("tag").GetString());
        var said = json.GetProperty("message");
        Assert.Equal(channel, said.GetProperty("channelId").GetString());
        Assert.Equal("general", said.GetProperty("channelName").GetString());
        Assert.Equal(message.MessageId, said.GetProperty("messageId").GetString());
        Assert.Equal("alice", said.GetProperty("authorName").GetString());
        Assert.DoesNotContain("secret words", System.Text.Encoding.UTF8.GetString(plaintext));

        // Bob mutes the server. Carol still hears of the next message; Bob does not.
        await clients.Notifications.SetMuteAsync(new Proto.SetMuteRequest
        {
            Scope = new Proto.NotificationScope { Server = new Proto.ServerScope() },
            Mute = new Proto.Mute()
        }, GrpcServer.As(bob));
        lock (gateway.Sent) gateway.Sent.Clear();

        await SayAsync(clients, alice, channel, "again");
        await PushedAsync(gateway, sent => sent.Target.GatewayToken == "carol");
        await Task.Delay(200);

        lock (gateway.Sent)
            Assert.DoesNotContain(gateway.Sent, sent => sent.Target.GatewayToken is "bob" or "alice");
    }

    [Fact]
    public async Task A_target_whose_token_is_gone_is_forgotten()
    {
        var gateway = new RecordingGateway { Answer = PushResult.Gone };
        await using var server = await StartAsync(gateway);
        var clients = Clients.Of(server);
        var (alice, _) = await server.RegisterAsync();
        var (_, bobId) = await server.RegisterAsync();
        var channel = await ChannelAsync(clients, alice);

        var targets = server.Services.GetRequiredService<IPushTargetStore>();
        await targets.SetAsync(new PushTargetRecord(
            Guid.Parse(bobId), Guid.NewGuid(), PushPlatform.Fcm, "stale", RandomNumberGenerator.GetBytes(32), "tag", DateTime.UtcNow), default);

        await SayAsync(clients, alice, channel, "hello");
        await PushedAsync(gateway, sent => sent.Target.GatewayToken == "stale");

        for (var tries = 0; tries < 100 && (await targets.ListAsync(Guid.Parse(bobId), default)).Count > 0; tries++)
            await Task.Delay(25);

        Assert.Empty(await targets.ListAsync(Guid.Parse(bobId), default));
    }

    [Fact]
    public async Task Reading_a_channel_clears_it_on_the_accounts_phones()
    {
        var gateway = new RecordingGateway();
        await using var server = await StartAsync(gateway);
        var clients = Clients.Of(server);
        var (alice, _) = await server.RegisterAsync();
        var (bob, bobId) = await server.RegisterAsync();
        var channel = await ChannelAsync(clients, alice);

        var key = RandomNumberGenerator.GetBytes(32);
        await server.Services.GetRequiredService<IPushTargetStore>().SetAsync(new PushTargetRecord(
            Guid.Parse(bobId), Guid.NewGuid(), PushPlatform.Apns, "bob", key, "tag", DateTime.UtcNow), default);

        var message = await SayAsync(clients, alice, channel, "hello");
        await clients.Notifications.MarkChannelReadAsync(
            new Proto.MarkChannelReadRequest { ChannelId = channel, MessageId = message.MessageId }, GrpcServer.As(bob));

        var clear = await PushedAsync(gateway, sent => sent.Kind == PushKind.Clear);
        var json = JsonDocument.Parse(Open(key, clear.Payload)).RootElement;
        Assert.Equal(channel, json.GetProperty("clear").GetProperty("channelId").GetString());
    }

    // ── The owner's switch ───────────────────────────────────────────────────

    [Fact]
    public async Task With_notifications_off_nothing_is_kept_told_or_pushed()
    {
        var gateway = new RecordingGateway();
        await using var server = await StartAsync(gateway, enabled: false);
        var clients = Clients.Of(server);
        var (alice, _) = await server.RegisterAsync();
        var (bob, bobId) = await server.RegisterAsync();
        var channel = await ChannelAsync(clients, alice);

        var refused = await Assert.ThrowsAsync<RpcException>(async () =>
            await clients.Notifications.GetNotificationStateAsync(new Proto.GetNotificationStateRequest(), GrpcServer.As(bob)));
        Assert.Equal("notifications_disabled", ReasonOf(refused));

        // Clients are not pointed at a gateway either.
        var info = await new Proto.ServerService.ServerServiceClient(server.Channel)
            .GetServerInfoAsync(new Proto.GetServerInfoRequest());
        Assert.False(info.HasPushGatewayUrl);

        await server.Services.GetRequiredService<IPushTargetStore>().SetAsync(new PushTargetRecord(
            Guid.Parse(bobId), Guid.NewGuid(), PushPlatform.Fcm, "bob", RandomNumberGenerator.GetBytes(32), "tag", DateTime.UtcNow), default);
        await SayAsync(clients, alice, channel, "hello");
        await Task.Delay(300);

        lock (gateway.Sent)
            Assert.Empty(gateway.Sent);
    }

    [Fact]
    public async Task With_notifications_on_clients_are_pointed_at_the_owners_gateway()
    {
        await using var server = await StartAsync();
        var info = await new Proto.ServerService.ServerServiceClient(server.Channel)
            .GetServerInfoAsync(new Proto.GetServerInfoRequest());
        Assert.Equal("https://push.test/", info.PushGatewayUrl);
    }

    // ── The push gateway startup check ───────────────────────────────────────

    private sealed class Answering(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }

    private static async Task<RaindropServer.Configuration.ConfigurationReport> CheckAsync(
        Func<HttpRequestMessage, HttpResponseMessage> answer, bool enabled = true, string? url = "https://push.test/")
    {
        var options = new NotificationOptions { Enabled = enabled, PushGatewayUrl = url is null ? null : new Uri(url) };
        var report = new RaindropServer.Configuration.ConfigurationReport();
        await new PushGatewayStartupCheck(options, () => new HttpClient(new Answering(answer))).CheckAsync(report, default);
        return report;
    }

    private static HttpResponseMessage Health(string json) =>
        new(System.Net.HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    [Fact]
    public async Task The_startup_check_asks_the_gateways_health_and_passes_one_that_pushes_everywhere()
    {
        Uri? asked = null;
        var report = await CheckAsync(request =>
        {
            asked = request.RequestUri;
            return Health("""{"apns":true,"fcm":true}""");
        });

        Assert.Equal("https://push.test/v1/health", asked?.ToString());
        Assert.False(report.HasProblems);
    }

    [Fact]
    public async Task The_startup_check_warns_about_a_missing_provider_and_an_unreachable_gateway()
    {
        var androidOnly = await CheckAsync(_ => Health("""{"apns":false,"fcm":true}"""));
        Assert.False(androidOnly.HasErrors);
        Assert.Contains(androidOnly.Problems, problem => problem.Message.Contains("Android only"));

        var unreachable = await CheckAsync(_ => throw new HttpRequestException("no route to host"));
        Assert.False(unreachable.HasErrors);
        Assert.True(unreachable.HasProblems);

        var noGateway = await CheckAsync(_ => throw new InvalidOperationException("not asked"), url: null);
        Assert.False(noGateway.HasErrors);
        Assert.True(noGateway.HasProblems);
    }

    [Fact]
    public async Task The_startup_check_fails_an_address_that_is_not_a_working_gateway()
    {
        Assert.True((await CheckAsync(_ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound))).HasErrors);
        Assert.True((await CheckAsync(_ => Health("<html>hello</html>"))).HasErrors);
        Assert.True((await CheckAsync(_ => Health("""{"apns":false,"fcm":false}"""))).HasErrors);
    }

    [Fact]
    public async Task The_startup_check_asks_nothing_while_notifications_are_off()
    {
        var report = await CheckAsync(_ => throw new InvalidOperationException("not asked"), enabled: false);
        Assert.False(report.HasProblems);
    }
}
