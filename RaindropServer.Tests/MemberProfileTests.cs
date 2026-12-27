using Google.Protobuf;
using Grpc.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RaindropServer.Members;
using RaindropServer.Users;
using Proto = RaindropServer.Grpc.Protocol;

namespace RaindropServer.Tests;

/// <summary>Members' sealed profiles, on every database under test.</summary>
public class MemberProfileStoreTests
{
    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task A_profile_is_replaced_found_listed_and_removed(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var store = driver.CreateMemberProfileStore(options);
        var (alice, bob, carol) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var first = new DateTime(2026, 12, 9, 10, 0, 0, 123, DateTimeKind.Utc);
        var second = first.AddMinutes(1);

        await store.PutAsync(new MemberProfileRecord(alice, [1, 2, 3], first), default);
        await store.PutAsync(new MemberProfileRecord(alice, [4, 5], second), default);
        await store.PutAsync(new MemberProfileRecord(bob, new byte[MemberProfileService.MaximumBytes], first), default);

        var found = await store.FindAsync([alice, bob, carol], default);
        Assert.Equal(2, found.Count);
        var mine = found.Single(p => p.UserId == alice);
        Assert.Equal([4, 5], mine.SealedProfile);
        Assert.Equal(second, mine.UpdatedAt);
        Assert.Equal(MemberProfileService.MaximumBytes, found.Single(p => p.UserId == bob).SealedProfile.Length);

        var updated = await store.ListUpdatedAsync(default);
        Assert.Equal(second, updated[alice]);
        Assert.False(updated.ContainsKey(carol));

        Assert.True(await store.DeleteAsync(alice, default));
        Assert.False(await store.DeleteAsync(alice, default));
        Assert.Empty(await store.FindAsync([alice], default));
        Assert.Empty(await store.FindAsync([], default));
    }
}

/// <summary>
/// Setting and reading profiles: the server keeps a blob it cannot read, at most 64 KiB, tells everyone
/// when it changes, shows it only for active members and forgets it with an erased account.
/// </summary>
public class MemberProfileServiceTests
{
    private sealed record Setup(MemberProfileService Profiles, MemberService Members, IUserStore Users, RecordingPublisher Events);

    private static async Task<Setup> CreateAsync()
    {
        var (driver, options) = await TestDatabases.OpenAsync("sqlite");
        var users = driver.CreateUserStore(options);
        var store = driver.CreateMemberProfileStore(options);
        var events = new RecordingPublisher();
        return new Setup(
            new MemberProfileService(users, store, events),
            new MemberService(users, new NobodyOnline(), store),
            users,
            events);
    }

    private sealed class NobodyOnline : IPresenceTracker
    {
        public Task<IReadOnlyDictionary<Guid, PresenceStatus>> GetAsync(
            IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyDictionary<Guid, PresenceStatus>>(new Dictionary<Guid, PresenceStatus>());
    }

    private static async Task<UserSession> MemberAsync(Setup setup) =>
        Sessions.For((await Sessions.ActiveUserAsync(setup.Users)).UserId);

    private static async Task<string> CodeOf(Func<Task> act) => (await Assert.ThrowsAsync<ApiException>(act)).Code;

    [Fact]
    public async Task A_profile_is_stored_shown_in_the_roster_and_announced()
    {
        var setup = await CreateAsync();
        var (alice, bob) = (await MemberAsync(setup), await MemberAsync(setup));

        var at = await setup.Profiles.SetAsync(alice, [9, 9, 9], default);
        Assert.NotNull(at);
        Assert.Equal(0, at.Value.Ticks % TimeSpan.TicksPerMillisecond);

        var profile = Assert.Single(await setup.Profiles.GetAsync(bob, [alice.UserId, bob.UserId], default));
        Assert.Equal([9, 9, 9], profile.SealedProfile);
        Assert.Equal(at, profile.UpdatedAt);

        var roster = (await setup.Members.ListAsync(bob, default)).Members;
        Assert.Equal(at, roster.Single(m => m.UserId == alice.UserId).ProfileUpdatedAt);
        Assert.Null(roster.Single(m => m.UserId == bob.UserId).ProfileUpdatedAt);

        var (type, data, audience) = Assert.Single(setup.Events.Published);
        Assert.Equal(MemberProfileService.ProfileUpdated, type);
        Assert.Equal(new MemberProfileEvent(alice.UserId, at), data);
        Assert.Null(audience);
    }

    [Fact]
    public async Task An_empty_profile_removes_it_and_says_so_once()
    {
        var setup = await CreateAsync();
        var alice = await MemberAsync(setup);
        await setup.Profiles.SetAsync(alice, [1], default);

        Assert.Null(await setup.Profiles.SetAsync(alice, [], default));
        Assert.Null(await setup.Profiles.SetAsync(alice, [], default));
        Assert.Empty(await setup.Profiles.GetAsync(alice, [alice.UserId], default));
        Assert.Equal(new MemberProfileEvent(alice.UserId, null), setup.Events.Published.Last().Data);
        Assert.Equal(2, setup.Events.Published.Count);
    }

    [Fact]
    public async Task Refuses_a_profile_over_64_KiB_and_more_than_12_at_once()
    {
        var setup = await CreateAsync();
        var alice = await MemberAsync(setup);

        Assert.NotNull(await setup.Profiles.SetAsync(alice, new byte[MemberProfileService.MaximumBytes], default));
        Assert.Equal("profile_too_large", await CodeOf(() =>
            setup.Profiles.SetAsync(alice, new byte[MemberProfileService.MaximumBytes + 1], default)));

        var twelve = Enumerable.Range(0, 12).Select(_ => Guid.NewGuid()).ToList();
        Assert.Empty(await setup.Profiles.GetAsync(alice, twelve, default));
        Assert.Equal("too_many_profiles", await CodeOf(() =>
            setup.Profiles.GetAsync(alice, [.. twelve, Guid.NewGuid()], default)));
    }

    [Fact]
    public async Task Somebody_who_left_is_not_shown_and_cannot_set_one()
    {
        var setup = await CreateAsync();
        var (alice, bob) = (await MemberAsync(setup), await MemberAsync(setup));
        await setup.Profiles.SetAsync(alice, [1], default);

        var record = (await setup.Users.FindByIdAsync(alice.UserId, default))!;
        await setup.Users.UpdateAsync(record with { Status = UserStatus.LeftDataPreserved }, default);

        Assert.Empty(await setup.Profiles.GetAsync(bob, [alice.UserId], default));
        Assert.Equal("invalid_session", await CodeOf(() => setup.Profiles.SetAsync(alice, [2], default)));
        Assert.Equal("invalid_session", await CodeOf(() => setup.Profiles.GetAsync(alice, [bob.UserId], default)));
    }

    [Fact]
    public async Task Erasing_an_account_removes_its_profile_but_leaving_with_data_kept_does_not()
    {
        var setup = await CreateAsync();
        var (alice, bob, carol) = (await MemberAsync(setup), await MemberAsync(setup), await MemberAsync(setup));
        await setup.Profiles.SetAsync(alice, [1], default);
        await setup.Profiles.SetAsync(bob, [2], default);
        var cleanup = new ErasedMemberProfileCleanup(setup.Profiles);

        async Task LeaveAsync(UserSession who, UserStatus status)
        {
            var record = (await setup.Users.FindByIdAsync(who.UserId, default))!;
            await setup.Users.UpdateAsync(record with { Status = status }, default);
            if (status == UserStatus.Erased)
                await cleanup.OnErasedAsync(who.UserId, default);
        }

        await LeaveAsync(alice, UserStatus.Erased);
        await LeaveAsync(bob, UserStatus.LeftDataPreserved);

        var updated = await setup.Members.ListAsync(carol, default);
        Assert.DoesNotContain(updated.Members, m => m.UserId == alice.UserId || m.UserId == bob.UserId);
        Assert.Equal(new MemberProfileEvent(alice.UserId, null), setup.Events.Published.Last().Data);

        // Bob's is still there for when he comes back.
        var record = (await setup.Users.FindByIdAsync(bob.UserId, default))!;
        await setup.Users.UpdateAsync(record with { Status = UserStatus.Active }, default);
        Assert.Single(await setup.Profiles.GetAsync(carol, [alice.UserId, bob.UserId], default));
    }
}

/// <summary>Profiles over gRPC: the calls, the roster field and the event.</summary>
public class MemberProfileGrpcTests
{
    [Fact]
    public async Task A_profile_set_by_one_member_reaches_another()
    {
        await using var server = await GrpcServer.StartAsync();
        var (alice, aliceId) = await server.RegisterAsync();
        var (bob, _) = await server.RegisterAsync();
        var members = new Proto.MemberService.MemberServiceClient(server.Channel);

        using var stream = new Proto.EventService.EventServiceClient(server.Channel).Connect(GrpcServer.As(bob));
        await GrpcTests.NextAsync(stream, Proto.ServerEvent.EventOneofCase.Ready);

        var set = await members.SetProfileAsync(
            new Proto.SetProfileRequest { SealedProfile = ByteString.CopyFrom(1, 2, 3) }, GrpcServer.As(alice));
        Assert.NotNull(set.UpdatedAt);

        var announced = await GrpcTests.NextAsync(stream, Proto.ServerEvent.EventOneofCase.MemberProfile);
        Assert.Equal(aliceId, announced.MemberProfile.UserId);
        Assert.Equal(set.UpdatedAt, announced.MemberProfile.UpdatedAt);

        var roster = await members.ListMembersAsync(new Proto.ListMembersRequest(), GrpcServer.As(bob));
        Assert.Equal(set.UpdatedAt, roster.Members.Single(m => m.UserId == aliceId).ProfileUpdatedAt);

        var got = await members.GetProfilesAsync(new Proto.GetProfilesRequest { UserIds = { aliceId } }, GrpcServer.As(bob));
        var profile = Assert.Single(got.Profiles);
        Assert.Equal(new byte[] { 1, 2, 3 }, profile.SealedProfile.ToByteArray());

        var tooLarge = await Assert.ThrowsAsync<RpcException>(() => members.SetProfileAsync(
            new Proto.SetProfileRequest { SealedProfile = ByteString.CopyFrom(new byte[MemberProfileService.MaximumBytes + 1]) },
            GrpcServer.As(alice)).ResponseAsync);
        Assert.Equal(StatusCode.InvalidArgument, tooLarge.StatusCode);
        Assert.Equal("profile_too_large", GrpcTests.ReasonOf(tooLarge));

        var removed = await members.SetProfileAsync(new Proto.SetProfileRequest(), GrpcServer.As(alice));
        Assert.Null(removed.UpdatedAt);
        var gone = await GrpcTests.NextAsync(stream, Proto.ServerEvent.EventOneofCase.MemberProfile);
        Assert.Null(gone.MemberProfile.UpdatedAt);

        await stream.RequestStream.CompleteAsync();
    }

    [Theory]
    [InlineData(false)] // erased on leaving
    [InlineData(true)]  // kept on leaving, erased when the retention runs out
    public async Task An_erased_account_leaves_no_profile_behind(bool preserveData)
    {
        await using var server = await GrpcServer.StartAsync(users: users => users.DataRetentionAfterLeaving = TimeSpan.FromDays(1));
        await server.RegisterAsync(); // the owner
        var (token, userId) = await server.RegisterAsync();
        var id = Guid.Parse(userId);
        await new Proto.MemberService.MemberServiceClient(server.Channel).SetProfileAsync(
            new Proto.SetProfileRequest { SealedProfile = ByteString.CopyFrom(1, 2, 3) }, GrpcServer.As(token));
        await new Proto.UserService.UserServiceClient(server.Channel).LeaveServerAsync(
            new Proto.LeaveServerRequest { PreserveData = preserveData }, GrpcServer.As(token));
        var profiles = server.Services.GetRequiredService<IMemberProfileStore>();

        if (preserveData)
        {
            // Still there while the account might come back.
            Assert.Single(await profiles.FindAsync([id], default));

            var users = server.Services.GetRequiredService<IUserStore>();
            var preserved = (await users.FindByIdAsync(id, default))!;
            await users.UpdateAsync(preserved with { DataExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1) }, default);
            var sweep = server.Services.GetServices<IHostedService>().OfType<RetentionCleanupService>().Single();
            Assert.Equal(1, await sweep.SweepAsync(default));
        }

        Assert.Empty(await profiles.FindAsync([id], default));
    }
}
