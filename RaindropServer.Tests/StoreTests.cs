using RaindropServer.Channels.Text;
using RaindropServer.Data.Relational;
using RaindropServer.E2ee;
using RaindropServer.Notifications;

namespace RaindropServer.Tests;

/// <summary>
/// The delivery service's and the message store's persistence, on every database under test. The
/// concurrency here is real: parallel requests race on one database, as they do in production.
/// </summary>
public class StoreTests
{
    private static HandshakeRecord Commit(Guid channelId, long epoch, byte fill = 1) =>
        new(channelId, epoch, [fill, 2, 3], Guid.NewGuid(), DateTime.UtcNow);

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task Racing_commits_for_one_epoch_accept_exactly_one(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var groups = driver.CreateMlsGroupStore(options);
        var channelId = Guid.NewGuid();
        Assert.True(await groups.TryCreateAsync(new MlsGroupRecord(channelId, 0, [9], 0, DateTime.UtcNow), default));
        Assert.False(await groups.TryCreateAsync(new MlsGroupRecord(channelId, 0, [9], 0, DateTime.UtcNow), default));

        var results = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(i => Task.Run(() => groups.TryAppendCommitAsync(Commit(channelId, 0, (byte)i), default))));

        Assert.Equal(1, results.Count(accepted => accepted));
        Assert.Equal(1, (await groups.FindAsync(channelId, default))!.Epoch);

        // The epoch that was taken stays taken; the next one is open.
        Assert.False(await groups.TryAppendCommitAsync(Commit(channelId, 0), default));
        Assert.True(await groups.TryAppendCommitAsync(Commit(channelId, 1), default));
        Assert.False(await groups.TryAppendCommitAsync(Commit(channelId, 5), default));
        Assert.Equal(2, (await groups.FindAsync(channelId, default))!.Epoch);
    }

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task Racing_resets_start_one_generation_which_takes_the_old_group_and_log_with_it(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var groups = driver.CreateMlsGroupStore(options);
        var channelId = Guid.NewGuid();
        var device = Guid.NewGuid();
        await groups.TryCreateAsync(new MlsGroupRecord(channelId, 0, [9], 0, DateTime.UtcNow), default);
        Assert.True(await groups.TryAppendCommitAsync(Commit(channelId, 0) with { SenderDeviceId = device }, default));
        Assert.Equal(device, Assert.Single(await groups.ReadLogAsync(channelId, 0, 10, default)).SenderDeviceId);
        Assert.Equal(0, await groups.GenerationAsync(channelId, default));

        MlsGroupResetRecord Reset(long generation, Guid user) => new(
            channelId, generation, DateTime.UtcNow, user, Guid.NewGuid(), GroupResetReports.Commit, 0, new byte[32],
            Guid.NewGuid(), device);
        var results = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => groups.TryResetAsync(Reset(1, Guid.NewGuid()), default))));

        Assert.Equal(1, results.Count(started => started));
        Assert.Equal(1, await groups.GenerationAsync(channelId, default));
        Assert.Null(await groups.FindAsync(channelId, default));
        Assert.Empty(await groups.ReadLogAsync(channelId, 0, 10, default));

        // The new generation's group starts again at epoch 0, under the same log key.
        await groups.TryCreateAsync(new MlsGroupRecord(channelId, 0, [8], 0, DateTime.UtcNow, 1), default);
        Assert.Equal(1, (await groups.FindAsync(channelId, default))!.Generation);
        Assert.True(await groups.TryAppendCommitAsync(Commit(channelId, 0), default));
        Assert.Null(Assert.Single(await groups.ReadLogAsync(channelId, 0, 10, default)).SenderDeviceId);

        var user = Guid.NewGuid();
        Assert.True(await groups.TryResetAsync(Reset(2, user), default));
        var latest = await groups.LatestResetByAsync(channelId, user, default);
        Assert.Equal(2, latest!.Generation);
        Assert.Equal(device, latest.SenderDeviceId);
        Assert.Equal([2L, 1L], (await groups.ListResetsAsync(channelId, 10, default)).Select(r => r.Generation));

        // Bans: one device, or every device of an account.
        var member = Guid.NewGuid();
        Assert.True(await groups.TryBanAsync(new MlsGroupBanRecord(channelId, member, device, user, DateTime.UtcNow), default));
        Assert.False(await groups.TryBanAsync(new MlsGroupBanRecord(channelId, member, device, user, DateTime.UtcNow), default));
        Assert.True(await groups.IsBannedAsync(channelId, member, device, default));
        Assert.False(await groups.IsBannedAsync(channelId, member, Guid.NewGuid(), default));
        Assert.False(await groups.IsBannedAsync(channelId, member, null, default));
        Assert.True(await groups.TryBanAsync(new MlsGroupBanRecord(channelId, member, null, user, DateTime.UtcNow), default));
        Assert.True(await groups.IsBannedAsync(channelId, member, Guid.NewGuid(), default));
        Assert.Contains(await groups.ListBansAsync(channelId, default), b => b.DeviceId is null);
        Assert.True(await groups.UnbanAsync(channelId, member, null, default));
        Assert.False(await groups.UnbanAsync(channelId, member, null, default));
        Assert.False(await groups.IsBannedAsync(channelId, member, Guid.NewGuid(), default));

        await groups.DeleteAsync(channelId, default);
        Assert.Equal(0, await groups.GenerationAsync(channelId, default));
        Assert.Empty(await groups.ListBansAsync(channelId, default));
    }

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task Group_info_is_kept_only_for_the_current_epoch_and_the_log_pages_and_prunes(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var groups = driver.CreateMlsGroupStore(options);
        var channelId = Guid.NewGuid();
        await groups.TryCreateAsync(new MlsGroupRecord(channelId, 0, null, 0, DateTime.UtcNow), default);
        for (var epoch = 0; epoch < 5; epoch++)
            Assert.True(await groups.TryAppendCommitAsync(Commit(channelId, epoch), default));

        Assert.False(await groups.PutGroupInfoAsync(channelId, 4, [1], DateTime.UtcNow, default));
        Assert.True(await groups.PutGroupInfoAsync(channelId, 5, [7, 7], DateTime.UtcNow, default));
        var group = (await groups.FindAsync(channelId, default))!;
        Assert.Equal([7, 7], group.GroupInfo);
        Assert.Equal(5, group.GroupInfoEpoch);

        Assert.Equal([2L, 3L], (await groups.ReadLogAsync(channelId, 2, 2, default)).Select(c => c.Epoch));
        await groups.PruneLogAsync(channelId, 3, default);
        Assert.Equal(3, await groups.OldestLogEpochAsync(channelId, default));

        await groups.DeleteAsync(channelId, default);
        Assert.Null(await groups.FindAsync(channelId, default));
        Assert.Null(await groups.OldestLogEpochAsync(channelId, default));
    }

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task Racing_claims_never_hand_out_a_one_time_key_package_twice(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var packages = driver.CreateKeyPackageStore(options);
        var (userId, deviceId) = (Guid.NewGuid(), Guid.NewGuid());
        var now = DateTime.UtcNow;

        await packages.AddAsync(Enumerable.Range(0, 5)
            .Select(i => new KeyPackageRecord(Guid.NewGuid(), userId, deviceId, [(byte)i], false, now.AddSeconds(i)))
            .ToList(), default);
        await packages.ReplaceLastResortAsync(new KeyPackageRecord(Guid.NewGuid(), userId, deviceId, [99], true, now), default);
        Assert.Equal(5, await packages.CountOneTimeAsync(userId, deviceId, default));

        var claims = await Task.WhenAll(Enumerable.Range(0, 12)
            .Select(_ => Task.Run(() => packages.ClaimAsync(userId, deviceId, default))));

        var oneTime = claims.Where(c => c is { LastResort: false }).Select(c => c!.PackageId).ToList();
        Assert.Equal(oneTime.Count, oneTime.Distinct().Count());
        Assert.All(claims, c => Assert.NotNull(c)); // the last resort covers the rest
        Assert.Equal(0, await packages.CountOneTimeAsync(userId, deviceId, default));

        // The last resort is never consumed, and a new one replaces the old.
        Assert.Equal([99], (await packages.ClaimAsync(userId, deviceId, default))!.KeyPackage);
        await packages.ReplaceLastResortAsync(new KeyPackageRecord(Guid.NewGuid(), userId, deviceId, [100], true, now), default);
        Assert.Equal([100], (await packages.ClaimAsync(userId, deviceId, default))!.KeyPackage);

        await packages.DeleteForDeviceAsync(userId, deviceId, default);
        Assert.Null(await packages.ClaimAsync(userId, deviceId, default));
    }

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task Welcomes_wait_for_their_device(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var welcomes = driver.CreateWelcomeStore(options);
        var (userId, deviceId, other) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var first = new WelcomeRecord(Guid.NewGuid(), userId, deviceId, Guid.NewGuid(), 1, [1], DateTime.UtcNow);
        var second = first with { WelcomeId = Guid.NewGuid(), Welcome = [2] };
        await welcomes.AddAsync([first, second, first with { WelcomeId = Guid.NewGuid(), DeviceId = other }], default);

        Assert.Equal(2, (await welcomes.ListAsync(userId, deviceId, default)).Count);
        await welcomes.DeleteAsync(userId, deviceId, [first.WelcomeId], default);
        Assert.Equal([2], (await welcomes.ListAsync(userId, deviceId, default)).Single().Welcome);
        await welcomes.DeleteForDeviceAsync(userId, deviceId, default);
        Assert.Empty(await welcomes.ListAsync(userId, deviceId, default));
        Assert.Single(await welcomes.ListAsync(userId, other, default));
    }

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task History_pages_exactly_across_plaintext_and_encrypted_messages(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var messages = driver.CreateTextMessageStore(options);
        var channelId = Guid.NewGuid();
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        // Interleaved, with some sharing a timestamp so the id has to break the tie.
        var written = new List<TextMessageRecord>();
        for (var i = 0; i < 11; i++)
        {
            var record = new TextMessageRecord
            {
                MessageId = Guid.NewGuid(),
                ChannelId = channelId,
                AuthorId = Guid.NewGuid(),
                SentAtUtc = start.AddSeconds(i / 2),
                Content = i % 3 == 0 ? $"plain {i}" : null,
                Ciphertext = i % 3 == 0 ? null : [(byte)i],
                Epoch = i % 3 == 0 ? null : i,
                SenderDeviceId = i % 3 == 0 ? null : Guid.NewGuid()
            };
            await messages.InsertAsync(record, default);
            written.Add(record);
        }

        var seen = new List<TextMessageRecord>();
        MessageCursor? before = null;
        while (true)
        {
            var page = await messages.ReadHistoryAsync(channelId, before, 3, default);
            if (page.Count == 0) break;
            seen.AddRange(page);
            before = MessageCursor.Of(page[^1]);
        }

        var expected = written
            .OrderByDescending(m => m.SentAtUtc)
            .ThenByDescending(m => m.MessageId.ToString(), StringComparer.Ordinal)
            .Select(m => m.MessageId);
        Assert.Equal(expected, seen.Select(m => m.MessageId));

        var encrypted = seen.First(m => m.IsEncrypted);
        Assert.NotNull(encrypted.Ciphertext);
        Assert.Null(encrypted.Content);

        // Deleting an encrypted message nulls its ciphertext and keeps the row.
        var found = (await messages.FindByIdAsync(encrypted.MessageId, default))!;
        await messages.UpdateAsync(found.AsDeleted(Guid.NewGuid(), DateTime.UtcNow), default);
        var tombstone = (await messages.FindByIdAsync(encrypted.MessageId, default))!;
        Assert.True(tombstone.IsDeleted && tombstone.IsEncrypted);
        Assert.Null(tombstone.Ciphertext);

        await messages.DeleteChannelMessagesAsync(channelId, default);
        Assert.Empty(await messages.ReadHistoryAsync(channelId, null, 50, default));
    }

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task The_first_identity_key_wins_and_revoked_devices_stay_revoked(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var devices = driver.CreateDeviceStore(options);
        var userId = Guid.NewGuid();

        var created = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() =>
            devices.TryCreateIdentityAsync(new UserIdentityRecord(userId, [(byte)i], DateTime.UtcNow), default))));
        Assert.Equal(1, created.Count(c => c));

        var device = new DeviceRecord(userId, Guid.NewGuid(), new byte[32], [1], DateTime.UtcNow, null);
        Assert.True(await devices.AddDeviceAsync(device, default));
        Assert.False(await devices.AddDeviceAsync(device, default));
        Assert.True(await devices.RevokeDeviceAsync(userId, device.DeviceId, DateTime.UtcNow, default));
        Assert.False(await devices.RevokeDeviceAsync(userId, device.DeviceId, DateTime.UtcNow, default));
        Assert.Empty(await devices.ListDevicesAsync([userId], includeRevoked: false, default));
        Assert.False((await devices.FindDeviceAsync(userId, device.DeviceId, default))!.IsActive);

        await devices.DeleteIdentityAsync(userId, default);
        Assert.Null(await devices.FindIdentityAsync(userId, default));
    }
}

/// <summary>
/// The dev-only "wipe on startup" path (<c>database.wipeOnStartup</c>). SQLite only, deliberately:
/// unlike SQLite (a fresh private file per <see cref="TestDatabases.OpenAsync"/>), the Postgres and
/// SQL Server test databases are shared across the whole suite, so a test that drops tables would
/// race every other test running against them in parallel. <see cref="RelationalDatabaseDriver.ResetSchemaAsync"/>
/// runs the identical <c>DROP TABLE IF EXISTS</c> text on all three drivers, so this still covers them.
/// </summary>
public class DatabaseResetTests
{
    [Fact]
    public async Task Resetting_drops_every_row_and_ensuring_again_leaves_a_working_empty_database()
    {
        var (driver, options) = await TestDatabases.OpenAsync("sqlite");
        var users = driver.CreateUserStore(options);
        var user = await Sessions.ActiveUserAsync(users);

        await driver.ResetSchemaAsync(options, default);
        await driver.EnsureSchemaAsync(options, default);

        Assert.Null(await users.FindByIdAsync(user.UserId, default));

        // Must be safe to run again on a database that is already empty — exactly what every startup
        // after the first does while the flag stays set.
        await driver.ResetSchemaAsync(options, default);
        await driver.EnsureSchemaAsync(options, default);
        await Sessions.ActiveUserAsync(users);
    }

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task Racing_read_markers_keep_the_latest_and_never_move_back(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var markers = driver.CreateReadMarkerStore(options);
        var userId = Guid.NewGuid();
        var channelId = Guid.NewGuid();
        var start = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var positions = Enumerable.Range(0, 16)
            .Select(i => new MessagePosition(start.AddSeconds(i), Guid.NewGuid()))
            .ToList();

        await Task.WhenAll(positions.Select(position => Task.Run(() =>
            markers.AdvanceAsync(new ReadMarkerRecord(userId, channelId, position, DateTime.UtcNow), default))));

        var kept = Assert.Single(await markers.ListAsync(userId, default));
        Assert.Equal(positions[^1], kept.Position);

        var back = await markers.AdvanceAsync(new ReadMarkerRecord(userId, channelId, positions[0], DateTime.UtcNow), default);
        Assert.False(back.Moved);
        Assert.Equal(positions[^1], back.Current.Position);

        // A floor has no message, and reads back without one.
        await markers.AdvanceAsync(new ReadMarkerRecord(userId, Guid.Empty, new MessagePosition(start, null), DateTime.UtcNow), default);
        Assert.Null((await markers.ListAsync(userId, default)).Single(m => m.ChannelId == Guid.Empty).Position.MessageId);
    }

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task Mutes_and_push_targets_are_replaced_in_place_and_removed(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var mutes = driver.CreateNotificationMuteStore(options);
        var targets = driver.CreatePushTargetStore(options);
        var userId = Guid.NewGuid();
        var channelId = Guid.NewGuid();
        var until = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        await mutes.SetAsync(new NotificationMuteRecord(userId, channelId, until, DateTime.UtcNow), default);
        await mutes.SetAsync(new NotificationMuteRecord(userId, channelId, null, DateTime.UtcNow), default);
        await mutes.SetAsync(new NotificationMuteRecord(userId, NotificationScope.Server, until, DateTime.UtcNow), default);
        var listed = await mutes.ListAsync(userId, default);
        Assert.Equal(2, listed.Count);
        Assert.Null(listed.Single(m => m.ScopeId == channelId).MutedUntilUtc);
        Assert.Equal(until, listed.Single(m => m.ScopeId == NotificationScope.Server).MutedUntilUtc);

        await mutes.DeleteScopeAsync(channelId, default);
        Assert.Single(await mutes.ListAsync(userId, default));

        var deviceId = Guid.NewGuid();
        var key = new byte[32];
        await targets.SetAsync(new PushTargetRecord(userId, deviceId, PushPlatform.Apns, "one", key, "tag", DateTime.UtcNow), default);
        await targets.SetAsync(new PushTargetRecord(userId, deviceId, PushPlatform.Fcm, "two", key, "tag", DateTime.UtcNow), default);
        var target = Assert.Single(await targets.ListAsync(userId, default));
        Assert.Equal(("two", PushPlatform.Fcm), (target.GatewayToken, target.Platform));

        await targets.RemoveAsync(userId, deviceId, default);
        Assert.Empty(await targets.ListAsync(userId, default));
    }

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task The_latest_message_skips_the_author_and_tombstones_and_history_reads_forward(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var messages = driver.CreateTextMessageStore(options);
        var channelId = Guid.NewGuid();
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        var start = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        TextMessageRecord Message(int second, Guid author) => new()
        {
            MessageId = Guid.NewGuid(), ChannelId = channelId, AuthorId = author, Content = "x", SentAtUtc = start.AddSeconds(second)
        };

        var first = Message(1, alice);
        var second = Message(2, bob);
        var third = Message(3, alice);
        foreach (var message in new[] { first, second, third })
            await messages.InsertAsync(message, default);
        await messages.UpdateAsync(third.AsDeleted(bob, start.AddSeconds(4)), default);

        Assert.Equal(second.MessageId, (await messages.FindLatestAsync(channelId, null, default))!.MessageId);
        Assert.Equal(first.MessageId, (await messages.FindLatestAsync(channelId, bob, default))!.MessageId);
        Assert.Null(await messages.FindLatestAsync(Guid.NewGuid(), null, default));

        var forward = await messages.ReadHistoryAfterAsync(channelId, MessageCursor.Of(first), 10, default);
        Assert.Equal([second.MessageId, third.MessageId], forward.Select(m => m.MessageId));
    }
}
