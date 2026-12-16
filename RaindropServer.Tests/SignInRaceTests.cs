using RaindropServer.E2ee;
using RaindropServer.Users;

namespace RaindropServer.Tests;

/// <summary>A device listener that runs a test's code when a device is added or an identity replaced.</summary>
public sealed class HookDeviceListener : IDeviceListener
{
    public Func<Guid, Task>? Hook { get; set; }

    public Task OnDeviceAddedAsync(DeviceRecord device, CancellationToken cancellationToken) =>
        Hook?.Invoke(device.UserId) ?? Task.CompletedTask;

    public Task OnIdentityReplacedAsync(Guid userId, CancellationToken cancellationToken) =>
        Hook?.Invoke(userId) ?? Task.CompletedTask;
}

/// <summary>Signing in while the member is removed, leaves or is erased: the stale row is never written back.</summary>
public partial class DeviceAuthTests
{
    /// <summary>Removes (bans) the member the way a moderator does: the ban holds, the row says removed.</summary>
    private static Func<Guid, Task> BanOnce(Setup setup, Gate gate)
    {
        var done = false;
        return async userId =>
        {
            if (done)
                return;
            done = true;
            gate.Refuse = request => request.Kind == AdmissionKind.Returning ? "banned" : null;
            var row = (await setup.Users.FindByIdAsync(userId, default))!;
            await setup.Users.UpdateAsync(row with { Status = UserStatus.Removed, LeftAtUtc = setup.Clock.Now }, default);
            setup.Sessions.RemoveAllForUser(userId);
        };
    }

    [Fact]
    public async Task A_member_removed_during_an_identity_replacement_stays_removed_with_no_session()
    {
        var gate = new Gate();
        var listener = new HookDeviceListener();
        var setup = await CreateAsync(admission: gate, listener: listener);
        var person = new TestIdentity();
        var phone = setup.Live(await setup.SignInAsync(person.NewDevice(), Name()));
        var words = new TestAuthority();
        await setup.Security.PutRecoveryAuthorityAsync(phone, words.Public, default);
        listener.Hook = BanOnce(setup, gate);

        var reborn = new TestIdentity(person.UserId).NewDevice();
        Assert.Equal("banned", await RefusalAsync(() => ReplaceAsync(setup, reborn, words, new TestAuthority())));

        Assert.Equal(UserStatus.Removed, (await setup.Users.FindByIdAsync(person.UserId, default))!.Status);
        Assert.False(setup.Sessions.TryValidate(phone.Token, out _));
        Assert.Equal(0, setup.Sessions.Count);
    }

    [Fact]
    public async Task A_member_removed_during_the_sign_in_of_a_new_device_stays_removed_with_no_session()
    {
        var gate = new Gate();
        var listener = new HookDeviceListener();
        var setup = await CreateAsync(admission: gate, listener: listener);
        var person = new TestIdentity();
        await setup.SignInAsync(person.NewDevice(), Name());
        setup.Sessions.RemoveAllForUser(person.UserId);
        listener.Hook = BanOnce(setup, gate);

        Assert.Equal("banned", await RefusalAsync(() => setup.SignInAsync(person.NewDevice())));

        Assert.Equal(UserStatus.Removed, (await setup.Users.FindByIdAsync(person.UserId, default))!.Status);
        Assert.Equal(0, setup.Sessions.Count);
    }

    [Fact]
    public async Task A_member_who_left_during_a_sign_in_is_not_made_active_again()
    {
        var listener = new HookDeviceListener();
        var setup = await CreateAsync(listener: listener);
        var person = new TestIdentity();
        await setup.SignInAsync(person.NewDevice(), Name());
        setup.Sessions.RemoveAllForUser(person.UserId);
        listener.Hook = async userId =>
        {
            var row = (await setup.Users.FindByIdAsync(userId, default))!;
            await setup.Users.UpdateAsync(row.AsErased(setup.Clock.Now), default);
        };

        Assert.Equal("invalid_credentials", await RefusalAsync(() => setup.SignInAsync(person.NewDevice())));

        var after = (await setup.Users.FindByIdAsync(person.UserId, default))!;
        Assert.Equal(UserStatus.Erased, after.Status);
        Assert.Null(after.Username);
        Assert.Equal(0, setup.Sessions.Count);
    }

    [Fact]
    public async Task Signing_in_again_updates_the_last_login_time()
    {
        var setup = await CreateAsync();
        var phone = new TestIdentity().NewDevice();
        await setup.SignInAsync(phone, Name());
        var first = (await setup.Users.FindByIdAsync(phone.Owner.UserId, default))!;

        await Task.Delay(20);
        await setup.SignInAsync(phone, withCertificate: false);

        var second = (await setup.Users.FindByIdAsync(phone.Owner.UserId, default))!;
        Assert.True(second.LastLoginAtUtc > first.LastLoginAtUtc);
        Assert.Equal((first.Username, first.Status), (second.Username, second.Status));
    }

    [Fact]
    public async Task A_member_who_left_signs_in_again_and_is_active()
    {
        var setup = await CreateAsync();
        var phone = new TestIdentity().NewDevice();
        await setup.SignInAsync(phone, Name());
        var row = (await setup.Users.FindByIdAsync(phone.Owner.UserId, default))!;
        await setup.Users.UpdateAsync(row with
        {
            Status = UserStatus.LeftDataPreserved, LeftAtUtc = setup.Clock.Now, DataExpiresAtUtc = setup.Clock.Now.AddDays(30)
        }, default);

        var session = setup.Live(await setup.SignInAsync(phone, withCertificate: false));

        var back = (await setup.Users.FindByIdAsync(phone.Owner.UserId, default))!;
        Assert.Equal(UserStatus.Active, back.Status);
        Assert.Null(back.LeftAtUtc);
        Assert.Null(back.DataExpiresAtUtc);
        Assert.Equal(phone.DeviceId, session.DeviceId);
    }
}
