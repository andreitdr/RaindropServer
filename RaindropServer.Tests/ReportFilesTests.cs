using System.Security.Cryptography;
using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using RaindropServer.Attachments;
using RaindropServer.Channels;
using RaindropServer.Channels.Text;
using RaindropServer.E2ee;
using RaindropServer.Roles;
using RaindropServer.Users;
using Proto = RaindropServer.Grpc.Protocol;

namespace RaindropServer.Tests;

/// <summary>A report's files in the store, on every database under test.</summary>
[Collection(MessageReportStoreTests.SharedReports)]
public class ReportFileStoreTests
{
    private static ReportedFile File(byte[]? key, string extension = "png") =>
        new(Guid.NewGuid(), AttachmentNames.FileKind, extension, 36, RandomNumberGenerator.GetBytes(32), key);

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task Files_come_back_in_order_and_only_long_closed_reports_lose_their_keys(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var store = driver.CreateMessageReportStore(options);
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var key = RandomNumberGenerator.GetBytes(32);

        var reports = Enumerable.Range(0, 4)
            .Select(i => MessageReportStoreTests.Report(Guid.NewGuid(), at.AddMinutes(i))).ToList();
        var (open, recent, old, bare) = (reports[0], reports[1], reports[2], reports[3]);
        ReportedFile[] files = [File(key, "jpg"), File(null, ""), File(key, "mp4")];
        await store.AddAsync(open, files, default);
        await store.AddAsync(recent, [File(key)], default);
        await store.AddAsync(old, [File(key)], default);
        await store.AddAsync(bare, default);

        var listed = await store.ListFilesAsync(reports.Select(r => r.ReportId).ToList(), default);
        Assert.Equal(files.Select(f => f.AttachmentId), listed[open.ReportId].Select(f => f.AttachmentId));
        Assert.Equal(["jpg", "", "mp4"], listed[open.ReportId].Select(f => f.Extension));
        Assert.Equal(files[0].CiphertextSha256, listed[open.ReportId][0].CiphertextSha256);
        Assert.Equal(key, listed[open.ReportId][0].Key);
        Assert.Null(listed[open.ReportId][1].Key);
        Assert.False(listed.ContainsKey(bare.ReportId));
        Assert.Empty(await store.ListFilesAsync([], default));

        await store.SetStatusAsync(recent.ReportId, ReportStatus.Dismissed, null, at.AddDays(8), null, default);
        await store.SetStatusAsync(old.ReportId, ReportStatus.Resolved, null, at, null, default);
        await store.EraseFileKeysAsync(at.AddDays(7), default);

        listed = await store.ListFilesAsync(reports.Select(r => r.ReportId).ToList(), default);
        Assert.NotNull(listed[open.ReportId][0].Key);
        Assert.NotNull(listed[recent.ReportId][0].Key);
        Assert.Null(Assert.Single(listed[old.ReportId]).Key);
    }

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task A_deleted_file_waits_for_the_last_report_holding_its_key(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var reports = driver.CreateMessageReportStore(options);
        var attachments = driver.CreateAttachmentStore(options);
        var at = new DateTime(2020, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        async Task<Guid> DeletedAsync()
        {
            var id = Guid.NewGuid();
            await attachments.InsertAsync(new AttachmentRecord
            {
                AttachmentId = id, ChannelId = Guid.NewGuid(), UploaderId = Guid.NewGuid(), UploaderDeviceId = Guid.NewGuid(),
                Kind = AttachmentNames.FileKind, Extension = "png", CiphertextSize = 36, ReceivedSize = 36,
                CiphertextSha256 = new byte[32], State = AttachmentState.Uploaded, CreatedAtUtc = at
            }, default);
            await attachments.MarkDeletedAsync(id, at, default);
            return id;
        }

        var (held, keyless) = (await DeletedAsync(), await DeletedAsync());
        var twice = new[] { MessageReportStoreTests.Report(Guid.NewGuid(), at), MessageReportStoreTests.Report(Guid.NewGuid(), at) };
        foreach (var report in twice)
            await reports.AddAsync(report, [
                File(new byte[32]) with { AttachmentId = held },
                File(null) with { AttachmentId = keyless }
            ], default);

        async Task<List<Guid>> RemovableAsync() =>
            (await attachments.ListDeletedAsync(10_000, default)).Select(a => a.AttachmentId).ToList();

        var removable = await RemovableAsync();
        Assert.DoesNotContain(held, removable);
        Assert.Contains(keyless, removable);

        await reports.SetStatusAsync(twice[0].ReportId, ReportStatus.Resolved, null, at, null, default);
        await reports.EraseFileKeysAsync(at.AddDays(1), default);
        Assert.DoesNotContain(held, await RemovableAsync());

        await reports.SetStatusAsync(twice[1].ReportId, ReportStatus.Resolved, null, at, null, default);
        await reports.EraseFileKeysAsync(at.AddDays(1), default);
        Assert.Contains(held, await RemovableAsync());
    }
}

/// <summary>
/// Revealing a message's files with a report, and opening them from it, on a whole server: with bytes that stand
/// in for ciphertext, since the server never looks inside.
/// </summary>
public class ReportFilesTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed record Sent(TextMessageRecord Message, IReadOnlyList<Guid> Files, byte[] Ciphertext);

    /// <summary>A server with its owner, an author with a device key of the test's, and a reporter.</summary>
    private sealed class Scene : IAsyncDisposable
    {
        public required GrpcServer Server { get; init; }
        public required Clock Time { get; init; }
        public required string OwnerToken { get; init; }
        public required string ReporterToken { get; init; }
        public required UserSession Author { get; init; }
        public required UserSession Reporter { get; init; }
        public required ChannelRecord Channel { get; init; }
        public required Ed25519PrivateKeyParameters Key { get; init; }

        public T Get<T>() where T : notnull => Server.Services.GetRequiredService<T>();
        public Proto.TextChannelService.TextChannelServiceClient Text => new(Server.Channel);
        public Proto.AttachmentService.AttachmentServiceClient Attachments => new(Server.Channel);

        public static async Task<Scene> CreateAsync()
        {
            var time = new Clock();
            var server = await GrpcServer.StartAsync(time: time);
            var (ownerToken, _) = await server.RegisterAsync();
            var (_, authorId) = await server.RegisterAsync();
            var (reporterToken, reporterId) = await server.RegisterAsync();
            var author = Sessions.For(Guid.Parse(authorId), Guid.NewGuid());
            var key = new Ed25519PrivateKeyParameters(new SecureRandom());
            await server.Services.GetRequiredService<IDeviceStore>().AddDeviceAsync(new DeviceRecord(
                author.UserId, author.DeviceId!.Value, key.GeneratePublicKey().GetEncoded(), [1], DateTime.UtcNow, null), default);

            return new Scene
            {
                Server = server, Time = time, OwnerToken = ownerToken, ReporterToken = reporterToken, Author = author,
                Reporter = Sessions.For(Guid.Parse(reporterId), Guid.NewGuid()), Key = key,
                Channel = await Sessions.ChannelAsync(server.Services.GetRequiredService<IChannelStore>(), Guid.NewGuid())
            };
        }

        /// <summary>A message carrying a file and its preview, in <paramref name="channel"/> or the scene's own.</summary>
        public async Task<Sent> SendAsync(ChannelRecord? channel = null)
        {
            channel ??= Channel;
            var service = Get<AttachmentService>();
            var ciphertext = RandomNumberGenerator.GetBytes((int)AttachmentFormat.CiphertextLength(500));
            var ids = new List<Guid>();
            foreach (var kind in new[] { AttachmentNames.FileKind, AttachmentNames.ThumbnailKind })
            {
                var upload = await service.CreateUploadAsync(Author,
                    new CreateUploadRequest(channel.ChannelId, "jpg", ciphertext.Length, kind), default);
                await service.WriteChunkAsync(Author, upload.AttachmentId, 0, new MemoryStream(ciphertext), default);
                await service.CompleteAsync(Author, new CompleteUploadRequest(upload.AttachmentId, SHA256.HashData(ciphertext)), default);
                ids.Add(upload.AttachmentId);
            }

            var message = new TextMessageRecord
            {
                MessageId = Guid.NewGuid(), ChannelId = channel.ChannelId, AuthorId = Author.UserId,
                SentAtUtc = Time.Now.UtcDateTime, Ciphertext = [1, 2, 3], Epoch = 1, SenderDeviceId = Author.DeviceId
            };
            var access = await Get<ChannelService>().ResolveAsync(Author.UserId, channel.ChannelId, ChannelType.Text, default);
            await service.AttachAsync(Author, access, message.MessageId, ids, default);
            await Get<ITextMessageStore>().InsertAsync(message, default);
            return new Sent(message, ids, ciphertext);
        }

        public Proto.ReportMessageRequest Report(Sent sent, string body, params (Guid Id, byte[] Key)[] revealed)
        {
            var hash = SHA256.HashData(sent.Ciphertext);
            return Report(sent, body, sent.Files.Select(id => (id.ToString("D"), hash)).ToArray(), revealed);
        }

        /// <summary>The same with the author's payload naming <paramref name="named"/>, whatever the message carries.</summary>
        public Proto.ReportMessageRequest Report(
            Sent sent, string body, (string Id, byte[] Hash)[] named, params (Guid Id, byte[] Key)[] revealed)
        {
            var signed = MessageReportService.CanonicalWithFiles(sent.Message.ChannelId, "c1", 42, "files", body,
                named.Select(file => new AttestedAttachment(file.Id, file.Hash)).ToList());
            var signer = new Ed25519Signer();
            signer.Init(forSigning: true, Key);
            signer.BlockUpdate(signed, 0, signed.Length);

            return new Proto.ReportMessageRequest
            {
                MessageId = sent.Message.MessageId.ToString("D"), Body = body, ClientMessageId = "c1", ClientSentAtUnixMs = 42,
                Type = "files", Attestation = ByteString.CopyFrom(signer.GenerateSignature()),
                AttestedFiles = new Proto.AttestedFiles
                {
                    Attachments = { named.Select(file => new Proto.AttestedAttachment
                    {
                        AttachmentId = file.Id, CiphertextSha256 = ByteString.CopyFrom(file.Hash)
                    }) }
                },
                RevealedFiles = { revealed.Select(file => new Proto.RevealedFile
                {
                    AttachmentId = file.Id.ToString("D"), Key = ByteString.CopyFrom(file.Key)
                }) }
            };
        }

        public async Task<Proto.MessageReport> ReportAsync(Proto.ReportMessageRequest request) =>
            (await Text.ReportMessageAsync(request, GrpcServer.As(ReporterToken))).Report;

        public async Task<byte[]> DownloadAsync(string token, Guid file, string? reportId)
        {
            var request = new Proto.DownloadRequest { AttachmentId = file.ToString("D") };
            if (reportId is not null)
                request.ReportId = reportId;
            using var download = Attachments.Download(request, GrpcServer.As(token));
            using var received = new MemoryStream();
            while (await download.ResponseStream.MoveNext(default))
                download.ResponseStream.Current.Data.WriteTo(received);
            return received.ToArray();
        }

        public async Task DeleteAsync(TextMessageRecord message) =>
            await Get<TextChannelService>().DeleteFromConsoleAsync(message.MessageId, default);

        public async Task SweepAsync()
        {
            foreach (var service in Server.Services.GetServices<IHostedService>())
            {
                if (service is ReportFileKeySweeper keys)
                    await keys.SweepAsync(default);
            }
            foreach (var service in Server.Services.GetServices<IHostedService>())
            {
                if (service is AttachmentMaintenanceService files)
                    await files.SweepAsync(default);
            }
        }

        public ValueTask DisposeAsync() => Server.DisposeAsync();
    }

    private static readonly byte[] FileKey = Enumerable.Repeat((byte)9, 32).ToArray();

    private static async Task<string> ReasonOf(Func<Task> call) =>
        GrpcTests.ReasonOf(await Assert.ThrowsAsync<RpcException>(call))!;

    [Fact]
    public async Task A_picture_with_no_caption_is_reported_and_opened_even_after_its_message_is_gone()
    {
        await using var scene = await Scene.CreateAsync();
        var sent = await scene.SendAsync();
        var report = await scene.ReportAsync(scene.Report(sent, "", (sent.Files[0], FileKey), (sent.Files[1], FileKey)));

        var listed = Assert.Single((await scene.Text.ListReportsAsync(
            new Proto.ListReportsRequest(), GrpcServer.As(scene.OwnerToken))).Reports);
        Assert.Equal("", listed.Body);
        Assert.Equal(sent.Files.Select(id => id.ToString("D")), listed.Files.Select(f => f.AttachmentId));
        Assert.Equal([Proto.AttachmentKind.File, Proto.AttachmentKind.Thumbnail], listed.Files.Select(f => f.Kind));
        Assert.Equal("jpg", listed.Files[0].Extension);
        Assert.Equal(sent.Ciphertext.Length, listed.Files[0].CiphertextSize);
        Assert.Equal(SHA256.HashData(sent.Ciphertext), listed.Files[0].CiphertextSha256.ToByteArray());
        Assert.Equal(FileKey, listed.Files[0].Key.ToByteArray());

        Assert.Equal(sent.Ciphertext, await scene.DownloadAsync(scene.OwnerToken, sent.Files[0], report.ReportId));

        // Its author deletes it: gone for the channel, still there for the report.
        await scene.DeleteAsync(sent.Message);
        await scene.SweepAsync();
        Assert.Equal("attachment_not_found", await ReasonOf(() => scene.DownloadAsync(scene.OwnerToken, sent.Files[0], null)));
        Assert.Equal(sent.Ciphertext, await scene.DownloadAsync(scene.OwnerToken, sent.Files[0], report.ReportId));

        // Closed, it can still be opened for a week, and closing it still says what it carried.
        var closed = (await scene.Text.ResolveReportAsync(new Proto.ResolveReportRequest
        {
            ReportId = report.ReportId, Status = Proto.ReportStatus.Resolved
        }, GrpcServer.As(scene.OwnerToken))).Report;
        Assert.Equal(2, closed.Files.Count);
        scene.Time.Now += MessageReportService.FileRetention - TimeSpan.FromHours(1);
        await scene.SweepAsync();
        Assert.NotNull(await scene.Get<IAttachmentStore>().FindAsync(sent.Files[0], default));

        // Then the key goes, and the file with it.
        scene.Time.Now += TimeSpan.FromHours(2);
        await scene.SweepAsync();
        Assert.Null(await scene.Get<IAttachmentStore>().FindAsync(sent.Files[0], default));
        var after = (await scene.Get<IMessageReportStore>().ListFilesAsync([Guid.Parse(report.ReportId)], default)).Values.Single();
        Assert.Equal(2, after.Count);
        Assert.All(after, file => Assert.Null(file.Key));
    }

    [Fact]
    public async Task Only_administrators_open_a_report_s_files_and_only_that_report_s()
    {
        await using var scene = await Scene.CreateAsync();
        var (sent, other) = (await scene.SendAsync(), await scene.SendAsync());
        var report = await scene.ReportAsync(scene.Report(sent, "look", (sent.Files[0], FileKey)));

        Assert.Equal("missing_permission", await ReasonOf(() =>
            scene.DownloadAsync(scene.ReporterToken, sent.Files[0], report.ReportId)));
        Assert.Equal("attachment_not_found", await ReasonOf(() =>
            scene.DownloadAsync(scene.OwnerToken, other.Files[0], report.ReportId)));
        Assert.Equal("attachment_not_found", await ReasonOf(() =>
            scene.DownloadAsync(scene.OwnerToken, sent.Files[0], Guid.NewGuid().ToString("D"))));

        // The preview's key was not revealed: it is listed, and cannot be opened.
        Assert.Equal(2, report.Files.Count);
        Assert.False(report.Files[1].HasKey);
        Assert.Equal("attachment_not_found", await ReasonOf(() =>
            scene.DownloadAsync(scene.OwnerToken, sent.Files[1], report.ReportId)));
    }

    [Fact]
    public async Task An_administrator_opens_a_direct_message_s_reported_file_without_seeing_the_channel()
    {
        await using var scene = await Scene.CreateAsync();
        var opened = await scene.Get<DirectMessageService>().OpenAsync(scene.Reporter, scene.Author.UserId, default);
        var direct = (await scene.Get<IChannelStore>().FindByIdAsync(opened.ChannelId, default))!;
        var sent = await scene.SendAsync(direct);
        var report = await scene.ReportAsync(scene.Report(sent, "look", (sent.Files[0], FileKey)));

        Assert.True(report.Direct);
        Assert.Equal("attachment_not_found", await ReasonOf(() => scene.DownloadAsync(scene.OwnerToken, sent.Files[0], null)));
        Assert.Equal(sent.Ciphertext, await scene.DownloadAsync(scene.OwnerToken, sent.Files[0], report.ReportId));
    }

    [Fact]
    public async Task Only_the_message_s_own_files_are_kept_each_once()
    {
        await using var scene = await Scene.CreateAsync();
        var (sent, other) = (await scene.SendAsync(), await scene.SendAsync());

        Assert.Equal("invalid_attachment", await ReasonOf(() =>
            scene.ReportAsync(scene.Report(sent, "look", (sent.Files[0], new byte[31])))));

        // Naming a file that is not the message's changes nothing: its author must not be able to keep it from
        // being reported that way.
        var odd = await scene.ReportAsync(scene.Report(sent, "look",
            (other.Files[0], FileKey), (sent.Files[0], FileKey), (sent.Files[0], new byte[32])));
        Assert.Equal(sent.Files.Select(id => id.ToString("D")), odd.Files.Select(f => f.AttachmentId));
        Assert.Equal(FileKey, odd.Files[0].Key.ToByteArray());

        // A client from before this reveals no keys: the files are listed all the same.
        var report = await scene.ReportAsync(scene.Report(sent, "look"));
        Assert.Equal(2, report.Files.Count);
        Assert.All(report.Files, file => Assert.False(file.HasKey));
    }

    [Theory]
    [InlineData("0b5e1c52-6c0e-4d0f-9a53-3f4f0d1f8a11")]
    [InlineData("no such file")]
    [InlineData("")]
    public async Task Naming_a_file_that_is_not_there_does_not_keep_a_message_from_being_reported(string bogus)
    {
        await using var scene = await Scene.CreateAsync();
        var sent = await scene.SendAsync();
        var hash = SHA256.HashData(sent.Ciphertext);

        // The picture is real, and shown to everybody; its preview is not.
        var request = scene.Report(sent, "", [(sent.Files[0].ToString("D"), hash), (bogus, hash)], (sent.Files[0], FileKey));
        request.RevealedFiles.Add(new Proto.RevealedFile { AttachmentId = bogus, Key = ByteString.CopyFrom(FileKey) });
        var report = await scene.ReportAsync(request);

        Assert.Equal(sent.Files.Select(id => id.ToString("D")), report.Files.Select(f => f.AttachmentId));
        Assert.True(report.Files[0].HasKey);
        Assert.False(report.Files[1].HasKey);
        Assert.Equal(sent.Ciphertext, await scene.DownloadAsync(scene.OwnerToken, sent.Files[0], report.ReportId));

        // Nor does a wrong hash for a file that is there: the report carries the server's.
        var wrong = await scene.ReportAsync(scene.Report(sent, "look", [(sent.Files[0].ToString("D"), new byte[32])]));
        Assert.Equal(hash, wrong.Files[0].CiphertextSha256.ToByteArray());

        // The names are signed all the same: they cannot be changed on the way.
        request.AttestedFiles.Attachments[1].AttachmentId = Guid.NewGuid().ToString("D");
        Assert.Equal("invalid_attestation", await ReasonOf(() => scene.ReportAsync(request)));
    }

    [Fact]
    public async Task Words_are_never_shown_with_another_message_s_files()
    {
        await using var scene = await Scene.CreateAsync();
        var (sent, other) = (await scene.SendAsync(), await scene.SendAsync());
        var hash = SHA256.HashData(sent.Ciphertext);
        var others = other.Files.Select(id => (id.ToString("D"), hash)).ToArray();

        // Genuinely signed for another message: its words stand, as a text message's would, without these files.
        var report = await scene.ReportAsync(scene.Report(sent, "look", others, (sent.Files[0], FileKey)));
        Assert.Equal("look", report.Body);
        Assert.Empty(report.Files);
        Assert.Equal("attachment_not_found", await ReasonOf(() =>
            scene.DownloadAsync(scene.OwnerToken, sent.Files[0], report.ReportId)));

        // With no words either, there is nothing to report.
        Assert.Equal("invalid_message", await ReasonOf(() => scene.ReportAsync(scene.Report(sent, "", others))));
    }

    [Fact]
    public async Task Text_may_be_missing_only_where_there_are_files()
    {
        await using var scene = await Scene.CreateAsync();
        var bare = new TextMessageRecord
        {
            MessageId = Guid.NewGuid(), ChannelId = scene.Channel.ChannelId, AuthorId = scene.Author.UserId,
            SentAtUtc = DateTime.UtcNow, Ciphertext = [1], Epoch = 1, SenderDeviceId = scene.Author.DeviceId
        };
        await scene.Get<ITextMessageStore>().InsertAsync(bare, default);

        Assert.Equal("invalid_message", await ReasonOf(() => scene.ReportAsync(scene.Report(new Sent(bare, [], [1]), ""))));
    }
}
