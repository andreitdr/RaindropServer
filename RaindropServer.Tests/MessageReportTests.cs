using Grpc.Core;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using RaindropServer.Channels;
using RaindropServer.Channels.Text;
using RaindropServer.Data;
using RaindropServer.Data.Migrations;
using RaindropServer.Data.Sqlite;
using RaindropServer.Roles;
using RaindropServer.Users;
using Proto = RaindropServer.Grpc.Protocol;

namespace RaindropServer.Tests;

/// <summary>Reports in the store: paging, filters and status changes, on every database under test.</summary>
[Collection(SharedReports)]
public class MessageReportStoreTests
{
    /// <summary>Tests adding reports to the shared databases run one after another: this class pages through and counts them all.</summary>
    internal const string SharedReports = "Reports in the shared databases";

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task Lists_newest_first_by_channel_and_status_and_pages_through_ties(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var store = driver.CreateMessageReportStore(options);
        var (here, there) = (Guid.NewGuid(), Guid.NewGuid());
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

        // Three at the same moment, so only the id keeps the pages apart.
        var reports = new List<MessageReportRecord>();
        for (var i = 0; i < 5; i++)
        {
            var report = Report(i % 2 == 0 ? here : there, i < 3 ? at : at.AddMinutes(i));
            reports.Add(report);
            await store.AddAsync(report, default);
        }

        // PostgreSQL and SQL Server are shared, so other tests' reports are there too; these two are on SQLite as well.
        var (otherOpen, otherClosed) = (Report(Guid.NewGuid(), at), Report(Guid.NewGuid(), at.AddMinutes(4)));
        await store.AddAsync(otherOpen, default);
        await store.AddAsync(otherClosed, default);
        await store.SetStatusAsync(otherClosed.ReportId, ReportStatus.Resolved, null, at, null, default);
        var own = reports.Select(r => r.ReportId).ToHashSet();

        var all = await store.ListAsync(here, [], null, 100, default);
        Assert.Equal(reports.Where(r => r.ChannelId == here).Count(), all.Count);
        Assert.All(all, r => Assert.Equal(here, r.ChannelId));

        // Every channel's, a page of two at a time: nothing twice, nothing missed, newest first.
        var seen = new List<MessageReportRecord>();
        MessageCursor? cursor = null;
        while (true)
        {
            var page = await store.ListAsync(null, [], cursor, 2, default);
            seen.AddRange(page);
            if (page.Count < 2)
                break;
            cursor = new MessageCursor(page[^1].ReportedAtUtc, page[^1].ReportId);
        }

        Assert.Equal(own.Order(), seen.Select(r => r.ReportId).Where(own.Contains).Order());
        Assert.Equal(seen.Count, seen.Select(r => r.ReportId).Distinct().Count());
        Assert.Equal(seen.OrderByDescending(r => r.ReportedAtUtc).ThenByDescending(r => r.ReportId.ToString()).Select(r => r.ReportId),
            seen.Select(r => r.ReportId));

        // Closing one moves it from the open list to the closed one, with who, when and why.
        var closed = reports[4];
        var by = Guid.NewGuid();
        var when = at.AddHours(1);
        Assert.True(await store.SetStatusAsync(closed.ReportId, ReportStatus.Dismissed, by, when, "fine", default));
        Assert.False(await store.SetStatusAsync(Guid.NewGuid(), ReportStatus.Resolved, by, when, null, default));

        Assert.DoesNotContain(await store.ListAsync(null, [ReportStatus.Open], null, 100, default), r => r.ReportId == closed.ReportId);
        var found = Assert.Single(await store.ListAsync(null, [ReportStatus.Resolved, ReportStatus.Dismissed], null, 100, default),
            r => own.Contains(r.ReportId));
        Assert.Equal(closed.ReportId, found.ReportId);
        Assert.Equal(ReportStatus.Dismissed, found.Status);
        Assert.Equal(by, found.ResolvedBy);
        Assert.Equal(when, found.ResolvedAtUtc);
        Assert.Equal("fine", found.ResolutionNote);

        // Counted by status. Only what this test changes is compared: the collection keeps the others from
        // adding reports meanwhile.
        var openBefore = await store.CountAsync(ReportStatus.Open, default);
        var dismissedBefore = await store.CountAsync(ReportStatus.Dismissed, default);

        // Reopened, it forgets all three.
        Assert.True(await store.SetStatusAsync(closed.ReportId, ReportStatus.Open, null, null, null, default));
        var reopened = (await store.FindAsync(closed.ReportId, default))!;
        Assert.Equal(ReportStatus.Open, reopened.Status);
        Assert.Null(reopened.ResolvedBy);
        Assert.Null(reopened.ResolvedAtUtc);
        Assert.Null(reopened.ResolutionNote);
        Assert.Equal(openBefore + 1, await store.CountAsync(ReportStatus.Open, default));
        Assert.Equal(dismissedBefore - 1, await store.CountAsync(ReportStatus.Dismissed, default));
        Assert.Null(await store.FindAsync(Guid.NewGuid(), default));
    }

    internal static MessageReportRecord Report(Guid channelId, DateTime reportedAt, Guid? authorId = null, Guid? reporterId = null) =>
        new(Guid.NewGuid(), Guid.NewGuid(), channelId, authorId ?? Guid.NewGuid(), Guid.NewGuid(), reporterId ?? Guid.NewGuid(),
            "what they said", "spam", reportedAt.AddMinutes(-5), reportedAt);
}

/// <summary>
/// Reviewing reports: who may list and close them (administrators, who are sent them as they are made), direct channels'
/// included, and what closing one tells the others.
/// </summary>
public class MessageReportServiceTests
{
    private sealed record Setup(
        MessageReportService Reports,
        IMessageReportStore Store,
        ChannelService Channels,
        DirectMessageService Direct,
        IChannelStore ChannelStore,
        IUserStore Users,
        IRoleStore Roles,
        RolePermissionResolver Resolver,
        RecordingPublisher Events,
        ChannelRecord Channel);

    private static async Task<Setup> CreateAsync()
    {
        var (driver, options) = await TestDatabases.OpenAsync("sqlite");
        var users = driver.CreateUserStore(options);
        var roles = driver.CreateRoleStore(options);
        var store = driver.CreateChannelStore(options);
        var blocks = driver.CreateMemberBlockStore(options);
        var reports = driver.CreateMessageReportStore(options);
        await RoleService.EnsureBuiltInRolesAsync(roles, new RoleOptions(), null, default);
        var channelOptions = new ChannelOptions();
        var resolver = new RolePermissionResolver(roles, users, new RolePermissionCache(), blocks, channelOptions);
        var events = new RecordingPublisher();
        var channels = new ChannelService(store, resolver, [], events, layout: driver.CreateChannelLayoutStore(options));

        return new Setup(
            new MessageReportService(channels, driver.CreateTextMessageStore(options), driver.CreateDeviceStore(options),
                reports, resolver, events, channelOptions),
            reports, channels,
            new DirectMessageService(channels, store, users, blocks, resolver, channelOptions),
            store, users, roles, resolver, events,
            await Sessions.ChannelAsync(store, Guid.NewGuid()));
    }

    private static async Task<UserSession> MemberAsync(Setup setup) =>
        Sessions.For((await Sessions.ActiveUserAsync(setup.Users)).UserId);

    private static Task<UserSession> AdministratorAsync(Setup setup) => HolderAsync(setup, Permission.Administrator);

    /// <summary>A member with a role of their own that grants <paramref name="permissions"/>.</summary>
    private static async Task<UserSession> HolderAsync(Setup setup, Permission permissions)
    {
        var holder = await MemberAsync(setup);
        var name = $"role{Guid.NewGuid():N}"[..20];
        var role = new RoleRecord
        {
            RoleId = Guid.NewGuid(),
            Name = name,
            NameNormalized = name,
            Permissions = permissions,
            Position = 1,
            Kind = RoleKind.Custom,
            CreatedAtUtc = DateTime.UtcNow
        };
        await setup.Roles.InsertAsync(role, default);
        await setup.Roles.AssignAsync(new RoleAssignment(holder.UserId, role.RoleId, DateTime.UtcNow, null), default);
        return holder;
    }

    private static async Task<MessageReportRecord> ReportAsync(Setup setup, Guid channelId, DateTime? at = null)
    {
        var report = MessageReportStoreTests.Report(channelId, at ?? DateTime.UtcNow);
        await setup.Store.AddAsync(report, default);
        return report;
    }

    private static async Task<string> CodeOf(Func<Task> act) => (await Assert.ThrowsAsync<ApiException>(act)).Code;

    [Fact]
    public async Task Every_channel_and_one_channel_need_administrator_and_manage_messages_is_not_enough()
    {
        var setup = await CreateAsync();
        var administrator = await AdministratorAsync(setup);
        var report = await ReportAsync(setup, setup.Channel.ChannelId);

        // Everything but administrator: deleting messages and removing people does not open reports.
        var moderator = await HolderAsync(setup, Permission.ManageMessages | Permission.KickMembers | Permission.BanMembers);
        foreach (var refused in new[] { await MemberAsync(setup), moderator })
        {
            Assert.Equal("missing_permission", await CodeOf(() =>
                setup.Reports.ListAsync(refused, new ListReportsRequest(Guid.Empty), default)));
            Assert.Equal("missing_permission", await CodeOf(() =>
                setup.Reports.ListAsync(refused, new ListReportsRequest(setup.Channel.ChannelId), default)));
        }

        var everywhere = await setup.Reports.ListAsync(administrator, new ListReportsRequest(Guid.Empty), default);
        var here = await setup.Reports.ListAsync(administrator, new ListReportsRequest(setup.Channel.ChannelId), default);
        Assert.Equal(report.ReportId, Assert.Single(everywhere.Reports).ReportId);
        Assert.Equal(report.ReportId, Assert.Single(here.Reports).ReportId);
        Assert.Equal(ReportStatus.Open, here.Reports[0].Status);
        Assert.False(here.Reports[0].Direct);
        Assert.Null(here.NextCursor);
    }

    [Fact]
    public async Task A_direct_channels_reports_are_listed_server_wide_to_administrators_outside_it()
    {
        var setup = await CreateAsync();
        var (alice, bob, administrator) = (await MemberAsync(setup), await MemberAsync(setup), await AdministratorAsync(setup));
        var direct = await setup.Direct.OpenAsync(alice, bob.UserId, default);
        var report = await ReportAsync(setup, direct.ChannelId);

        var listed = Assert.Single((await setup.Reports.ListAsync(administrator, new ListReportsRequest(Guid.Empty), default)).Reports);
        Assert.Equal(report.ReportId, listed.ReportId);
        Assert.True(listed.Direct);

        // Nobody outside it can name the direct channel itself.
        Assert.Equal("channel_not_found", await CodeOf(() =>
            setup.Reports.ListAsync(administrator, new ListReportsRequest(direct.ChannelId), default)));
        Assert.Equal("missing_permission", await CodeOf(() =>
            setup.Reports.ListAsync(alice, new ListReportsRequest(direct.ChannelId), default)));

        // And the administrator may close it.
        var closed = await setup.Reports.ResolveAsync(administrator,
            new ResolveReportRequest(report.ReportId, ReportStatus.Resolved), default);
        Assert.Equal(ReportStatus.Resolved, closed.Status);
        Assert.True(closed.Direct);
    }

    [Fact]
    public async Task Filters_by_status_and_pages_without_repeating_or_skipping()
    {
        var setup = await CreateAsync();
        var administrator = await AdministratorAsync(setup);
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var reports = new List<MessageReportRecord>();
        for (var i = 0; i < 5; i++)
            reports.Add(await ReportAsync(setup, setup.Channel.ChannelId, i < 3 ? at : at.AddMinutes(i)));

        await setup.Reports.ResolveAsync(administrator, new ResolveReportRequest(reports[0].ReportId, ReportStatus.Dismissed), default);

        var seen = new List<MessageReportSummary>();
        string? cursor = null;
        do
        {
            var page = await setup.Reports.ListAsync(administrator,
                new ListReportsRequest(Guid.Empty, [ReportStatus.Open], cursor, 2), default);
            Assert.True(page.Reports.Count <= 2);
            seen.AddRange(page.Reports);
            cursor = page.NextCursor;
        } while (cursor is not null);

        Assert.Equal(reports.Skip(1).Select(r => r.ReportId).Order(), seen.Select(r => r.ReportId).Order());

        var closed = await setup.Reports.ListAsync(administrator,
            new ListReportsRequest(Guid.Empty, [ReportStatus.Resolved, ReportStatus.Dismissed]), default);
        Assert.Equal(reports[0].ReportId, Assert.Single(closed.Reports).ReportId);

        Assert.Equal("invalid_cursor", await CodeOf(() =>
            setup.Reports.ListAsync(administrator, new ListReportsRequest(Guid.Empty, Before: "nonsense"), default)));
    }

    [Fact]
    public async Task Resolving_dismissing_and_reopening_say_who_when_and_why_and_tell_the_administrators_once()
    {
        var setup = await CreateAsync();
        var administrator = await AdministratorAsync(setup);
        var report = await ReportAsync(setup, setup.Channel.ChannelId);

        var resolved = await setup.Reports.ResolveAsync(administrator,
            new ResolveReportRequest(report.ReportId, ReportStatus.Resolved, "  removed the message  "), default);
        Assert.Equal(ReportStatus.Resolved, resolved.Status);
        Assert.Equal(administrator.UserId, resolved.ResolvedBy);
        Assert.NotNull(resolved.ResolvedAtUtc);
        Assert.Equal("removed the message", resolved.ResolutionNote);

        // The same again changes nothing and says nothing.
        await setup.Reports.ResolveAsync(administrator,
            new ResolveReportRequest(report.ReportId, ReportStatus.Resolved, "removed the message"), default);
        var updated = setup.Events.Published.Where(e => e.Type == MessageReportService.MessageReportUpdated).ToList();
        Assert.Single(updated);
        Assert.True(await updated[0].Audience!(administrator.UserId, default));
        Assert.False(await updated[0].Audience!((await MemberAsync(setup)).UserId, default));
        Assert.False(await updated[0].Audience!((await HolderAsync(setup, Permission.ManageMessages)).UserId, default));

        var reopened = await setup.Reports.ResolveAsync(administrator,
            new ResolveReportRequest(report.ReportId, ReportStatus.Open, "ignored"), default);
        Assert.Equal(ReportStatus.Open, reopened.Status);
        Assert.Null(reopened.ResolvedBy);
        Assert.Null(reopened.ResolvedAtUtc);
        Assert.Null(reopened.ResolutionNote);

        // From the console nobody is named.
        var dismissed = await setup.Reports.ResolveFromConsoleAsync(
            new ResolveReportRequest(report.ReportId, ReportStatus.Dismissed), default);
        Assert.Equal(ReportStatus.Dismissed, dismissed.Status);
        Assert.Null(dismissed.ResolvedBy);
        Assert.Equal(3, setup.Events.Published.Count(e => e.Type == MessageReportService.MessageReportUpdated));
    }

    [Fact]
    public async Task Closing_refuses_what_it_cannot_do()
    {
        var setup = await CreateAsync();
        var (member, administrator) = (await MemberAsync(setup), await AdministratorAsync(setup));
        var report = await ReportAsync(setup, setup.Channel.ChannelId);

        Assert.Equal("invalid_report_status", await CodeOf(() =>
            setup.Reports.ResolveAsync(administrator, new ResolveReportRequest(report.ReportId, null), default)));
        Assert.Equal("invalid_reason", await CodeOf(() =>
            setup.Reports.ResolveAsync(administrator,
                new ResolveReportRequest(report.ReportId, ReportStatus.Resolved, new string('x', 501)), default)));
        Assert.Equal("report_not_found", await CodeOf(() =>
            setup.Reports.ResolveAsync(administrator, new ResolveReportRequest(Guid.NewGuid(), ReportStatus.Resolved), default)));
        Assert.Equal("missing_permission", await CodeOf(() =>
            setup.Reports.ResolveAsync(member, new ResolveReportRequest(report.ReportId, ReportStatus.Resolved), default)));
        var moderator = await HolderAsync(setup, Permission.ManageMessages);
        Assert.Equal("missing_permission", await CodeOf(() =>
            setup.Reports.ResolveAsync(moderator, new ResolveReportRequest(report.ReportId, ReportStatus.Resolved), default)));
        // Nor do they learn whether there is such a report.
        Assert.Equal("missing_permission", await CodeOf(() =>
            setup.Reports.ResolveAsync(moderator, new ResolveReportRequest(Guid.NewGuid(), ReportStatus.Resolved), default)));
        Assert.Empty(setup.Events.Published);
    }

    [Fact]
    public async Task A_deleted_channels_reports_are_still_listed_and_closed_server_wide()
    {
        var setup = await CreateAsync();
        var administrator = await AdministratorAsync(setup);
        var report = await ReportAsync(setup, setup.Channel.ChannelId);
        await setup.ChannelStore.DeleteAsync(setup.Channel.ChannelId, default);

        var listed = Assert.Single((await setup.Reports.ListAsync(administrator, new ListReportsRequest(Guid.Empty), default)).Reports);
        Assert.Equal(report.ReportId, listed.ReportId);
        Assert.False(listed.Direct);

        var dismissed = await setup.Reports.ResolveAsync(administrator,
            new ResolveReportRequest(report.ReportId, ReportStatus.Dismissed), default);
        Assert.Equal(ReportStatus.Dismissed, dismissed.Status);
    }
}

/// <summary>Reports written before migration 10 read back as open.</summary>
public class ReportStatusMigrationTests
{
    [Fact]
    public async Task A_report_from_before_the_status_column_is_open()
    {
        var driver = new SqliteDatabaseDriver();
        var options = new DatabaseOptions
        {
            Provider = "sqlite",
            ConnectionString = $"Data Source={Path.Combine(Path.GetTempPath(), $"raindrop-reports-{Guid.NewGuid():N}.db")}"
        };
        await driver.EnsureSchemaAsync(options, default);
        var before = SchemaMigrations.All.Where(m => m.Version < 10).ToList();
        await driver.MigrateSchemaAsync(options, before, default);

        var reportId = Guid.NewGuid();
        await using (var connection = new SqliteConnection(options.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
                "INSERT INTO raindrop_message_reports (report_id, message_id, channel_id, author_id, device_id, reporter_id, body, reason, sent_at, reported_at) " +
                $"VALUES ('{reportId}', '{Guid.NewGuid()}', '{Guid.NewGuid()}', '{Guid.NewGuid()}', '{Guid.NewGuid()}', '{Guid.NewGuid()}', 'old', NULL, " +
                "'2026-01-01T00:00:00.0000000Z', '2026-01-01T00:01:00.0000000Z')";
            await command.ExecuteNonQueryAsync();
        }

        await driver.MigrateSchemaAsync(options, SchemaMigrations.All, default);
        var report = (await driver.CreateMessageReportStore(options).FindAsync(reportId, default))!;
        Assert.Equal(ReportStatus.Open, report.Status);
        Assert.Null(report.ResolvedBy);
        Assert.Null(report.ResolvedAtUtc);
    }
}

/// <summary>Reviewing reports over gRPC: the server-wide page, closing one, and the refusals.</summary>
public class MessageReportGrpcTests
{
    [Fact]
    public async Task The_owner_pages_through_every_channels_reports_and_closes_one()
    {
        await using var server = await GrpcServer.StartAsync();
        var (owner, _) = await server.RegisterAsync();
        var (member, _) = await server.RegisterAsync();
        var text = new Proto.TextChannelService.TextChannelServiceClient(server.Channel);
        var store = server.Services.GetRequiredService<IMessageReportStore>();

        var at = DateTime.UtcNow;
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var report = MessageReportStoreTests.Report(Guid.NewGuid(), at.AddSeconds(i));
            ids.Add(report.ReportId);
            await store.AddAsync(report, default);
        }

        var first = await text.ListReportsAsync(new Proto.ListReportsRequest
        {
            Statuses = { Proto.ReportStatus.Open },
            Limit = 2
        }, GrpcServer.As(owner));
        Assert.Equal(2, first.Reports.Count);
        Assert.True(first.HasNextCursor);
        Assert.All(first.Reports, r => Assert.Equal(Proto.ReportStatus.Open, r.Status));

        var second = await text.ListReportsAsync(new Proto.ListReportsRequest
        {
            Statuses = { Proto.ReportStatus.Open },
            Limit = 2,
            Before = first.NextCursor
        }, GrpcServer.As(owner));
        Assert.False(second.HasNextCursor);
        Assert.Equal(ids.Select(id => id.ToString("D")).Order(),
            first.Reports.Concat(second.Reports).Select(r => r.ReportId).Order());

        var resolved = await text.ResolveReportAsync(new Proto.ResolveReportRequest
        {
            ReportId = ids[0].ToString("D"),
            Status = Proto.ReportStatus.Resolved,
            Note = "handled"
        }, GrpcServer.As(owner));
        Assert.Equal(Proto.ReportStatus.Resolved, resolved.Report.Status);
        Assert.Equal("handled", resolved.Report.ResolutionNote);
        Assert.True(resolved.Report.HasResolvedBy);
        Assert.NotNull(resolved.Report.ResolvedAt);

        var closed = await text.ListReportsAsync(new Proto.ListReportsRequest
        {
            Statuses = { Proto.ReportStatus.Resolved, Proto.ReportStatus.Dismissed }
        }, GrpcServer.As(owner));
        Assert.Equal(ids[0].ToString("D"), Assert.Single(closed.Reports).ReportId);

        var unspecified = await Assert.ThrowsAsync<RpcException>(() => text.ResolveReportAsync(
            new Proto.ResolveReportRequest { ReportId = ids[1].ToString("D") }, GrpcServer.As(owner)).ResponseAsync);
        Assert.Equal(StatusCode.InvalidArgument, unspecified.StatusCode);
        Assert.Equal("invalid_report_status", GrpcTests.ReasonOf(unspecified));

        var refused = await Assert.ThrowsAsync<RpcException>(() => text.ListReportsAsync(
            new Proto.ListReportsRequest(), GrpcServer.As(member)).ResponseAsync);
        Assert.Equal("missing_permission", GrpcTests.ReasonOf(refused));
    }
}
