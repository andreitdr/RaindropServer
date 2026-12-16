using System.Buffers.Binary;
using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;
using RaindropServer.E2ee;
using RaindropServer.Security;
using RaindropServer.Users;

namespace RaindropServer.Tests;

/// <summary>A recovery authority as the Rust core makes one, with the private half only the words would open.</summary>
public sealed class TestAuthority
{
    private readonly Ed25519PrivateKeyParameters _key = new(new SecureRandom());

    public TestAuthority() => Public = new RecoveryAuthority(
        Guid.NewGuid().ToString("N"), _key.GeneratePublicKey().GetEncoded(), [1, 2, 3]);

    public RecoveryAuthority Public { get; }

    public byte[] Sign(byte[] message) => TestDevice.Sign(_key, message);
}

/// <summary>A device listener whose revoke callback a test supplies.</summary>
public sealed class CallbackDeviceListener(Func<DeviceRecord, CancellationToken, Task> revoked) : IDeviceListener
{
    public Task OnDeviceRevokedAsync(DeviceRecord device, CancellationToken cancellationToken) => revoked(device, cancellationToken);
}

/// <summary>A replacement store whose swap commits and then fails, as a lost acknowledgement does.</summary>
public sealed class CommitThenThrowStore(IIdentityReplacementStore inner) : IIdentityReplacementStore
{
    public Task<RecoveryAuthorityRecord?> FindAuthorityAsync(Guid userId, CancellationToken cancellationToken) =>
        inner.FindAuthorityAsync(userId, cancellationToken);

    public Task<RecoveryAuthorityRecord?> FindAuthorityByLookupAsync(string lookupId, CancellationToken cancellationToken) =>
        inner.FindAuthorityByLookupAsync(lookupId, cancellationToken);

    public Task<bool> TryAddAuthorityAsync(RecoveryAuthorityRecord authority, CancellationToken cancellationToken) =>
        inner.TryAddAuthorityAsync(authority, cancellationToken);

    public Task<bool> TryRotateAuthorityAsync(
        byte[] currentKey, RecoveryAuthorityRecord next, CancellationToken cancellationToken) =>
        inner.TryRotateAuthorityAsync(currentKey, next, cancellationToken);

    public Task<IReadOnlyList<DisplacedAuthenticatorRecord>> ListDisplacedAsync(Guid userId, CancellationToken cancellationToken) =>
        inner.ListDisplacedAsync(userId, cancellationToken);

    public Task AddDisplacedAsync(DisplacedAuthenticatorRecord displaced, CancellationToken cancellationToken) =>
        inner.AddDisplacedAsync(displaced, cancellationToken);

    public Task DeleteDisplacedAsync(Guid userId, DateTime beforeUtc, CancellationToken cancellationToken) =>
        inner.DeleteDisplacedAsync(userId, beforeUtc, cancellationToken);

    public Task DeleteAllAsync(Guid userId, CancellationToken cancellationToken) =>
        inner.DeleteAllAsync(userId, cancellationToken);

    public async Task<bool> TrySwapAsync(IdentitySwap swap, CancellationToken cancellationToken)
    {
        await inner.TrySwapAsync(swap, CancellationToken.None);
        throw new IOException("The acknowledgement was lost.");
    }
}

/// <summary>Replacing an account's identity with the recovery words.</summary>
public partial class DeviceAuthTests
{
    private static async Task<SessionResponse> ReplaceAsync(
        Setup setup, TestDevice device, TestAuthority signer, TestAuthority next,
        string? code = null, byte[]? serverKey = null, RecoveryAuthority? sent = null, string? claim = null)
    {
        var userId = device.Owner.UserId;
        var challenge = await setup.Auth.BeginAsync(userId, default);
        var signature = signer.Sign(
            next.Public.ReplacementBytes(serverKey ?? ServerKey, userId, challenge.Nonce, device.Certificate));
        return await setup.Auth.CompleteAsync(
            new CompleteAuthRequest(userId, device.DeviceId, challenge.Nonce,
                device.SignChallenge(ServerKey, challenge.Nonce), device.Certificate, null, code, claim,
                IdentityReplacement: new IdentityReplacementProof(signature, sent ?? next.Public)),
            default);
    }

    /// <summary>An account with an authenticator for longer than a displaced one counts, and an authority.</summary>
    private static async Task<(Setup Setup, TestIdentity Person, UserSession Phone, TestAuthority Words)> WithWordsAsync(
        params string[] backupCodes)
    {
        var (setup, person, phone) = await WithAuthenticatorAsync(backupCodes);
        var words = new TestAuthority();
        await setup.Security.PutRecoveryAuthorityAsync(phone, words.Public, default);
        setup.Clock.Now += TimeSpan.FromDays(31);
        return (setup, person, phone, words);
    }

    private static Task EnrollAsync(Setup setup, UserSession session, byte fill)
    {
        var secret = Enumerable.Repeat(fill, 20).ToArray();
        return setup.Security.EnrollAuthenticatorAsync(session,
            new EnrollAuthenticatorRequest(secret, Totp.Code(secret, Totp.StepAt(setup.Clock.Now)), []), default);
    }

    [Fact]
    public async Task The_recovery_words_and_a_code_replace_the_identity_and_lock_the_old_one_out()
    {
        var (setup, person, phone, words) = await WithWordsAsync();
        await setup.Security.PutVaultAsync(phone, new PutIdentityVaultRequest(LookupId, [1], [2]), default);
        var before = (await setup.Users.FindByIdAsync(person.UserId, default))!;
        var reborn = new TestIdentity(person.UserId).NewDevice();
        var next = new TestAuthority();

        var session = setup.Live(await ReplaceAsync(setup, reborn, words, next, CodeAt(setup)));

        Assert.Equal(reborn.DeviceId, session.DeviceId);
        var after = (await setup.Users.FindByIdAsync(person.UserId, default))!;
        Assert.Equal((before.Username, before.CreatedAtUtc, UserStatus.Active), (after.Username, after.CreatedAtUtc, after.Status));

        // The old identity is out: its session, its devices, and any new device it certifies.
        Assert.False(setup.Sessions.TryValidate(phone.Token, out _));
        Assert.Equal("identity_mismatch", await RefusalAsync(() => setup.SignInAsync(person.NewDevice(), code: CodeAt(setup))));
        Assert.Equal("vault_not_found", await RefusalAsync(() => setup.Security.GetSealedRootAsync(LookupId, default)));
        Assert.False((await setup.Security.GetAuthenticatorStatusAsync(session, default)).Enabled);

        // Everybody is told, with the reason, and can look it up later.
        Assert.Contains(setup.Events.Published, e => e.Data is IdentityResetEvent { Reason: IdentityResetReason.RecoveryWords });
        var listed = Assert.Single((await setup.Devices.ListDevicesAsync(
            session, new ListDevicesRequest([person.UserId]), default)).Users);
        Assert.Equal(reborn.DeviceId, Assert.Single(listed.Devices).DeviceId);
        Assert.Equal(IdentityResetReason.RecoveryWords, listed.ResetReason);
        Assert.Equal(setup.Clock.Now, listed.ResetAtUtc);

        // The old words approve nothing more; the new ones do.
        Assert.Equal("invalid_replacement", await RefusalAsync(() =>
            ReplaceAsync(setup, new TestIdentity(person.UserId).NewDevice(), words, new TestAuthority())));
        await ReplaceAsync(setup, new TestIdentity(person.UserId).NewDevice(), next, new TestAuthority());
    }

    [Fact]
    public async Task Without_the_words_every_replacement_is_refused_alike()
    {
        var (setup, person, phone, words) = await WithWordsAsync();
        var next = new TestAuthority();
        TestDevice Reborn() => new TestIdentity(person.UserId).NewDevice();

        // Somebody else's words; a signature for another server; a next authority that was not signed.
        Assert.Equal("invalid_replacement", await RefusalAsync(() =>
            ReplaceAsync(setup, Reborn(), new TestAuthority(), next, CodeAt(setup))));
        Assert.Equal("invalid_replacement", await RefusalAsync(() =>
            ReplaceAsync(setup, Reborn(), words, next, CodeAt(setup), serverKey: [4, .. new byte[64]])));
        Assert.Equal("invalid_replacement", await RefusalAsync(() =>
            ReplaceAsync(setup, Reborn(), words, next, CodeAt(setup), sent: new TestAuthority().Public)));
        Assert.Equal("invalid_replacement", await RefusalAsync(() =>
            ReplaceAsync(setup, Reborn(), words, next, CodeAt(setup), sent: next.Public with { SealedKey = [] })));

        // No such account, and the same identity again, read the same.
        Assert.Equal("invalid_replacement", await RefusalAsync(() =>
            ReplaceAsync(setup, new TestIdentity().NewDevice(), words, next, CodeAt(setup))));
        Assert.Equal("invalid_replacement", await RefusalAsync(() =>
            ReplaceAsync(setup, person.NewDevice(), words, next, CodeAt(setup))));
        Assert.Equal("invalid_replacement", await RefusalAsync(() =>
            ReplaceAsync(setup, Reborn(), words, next, CodeAt(setup), claim: "RDC1-x")));

        // Nothing changed.
        Assert.True(setup.Sessions.TryValidate(phone.Token, out _));
        Assert.DoesNotContain(setup.Events.Published, e => e.Data is IdentityResetEvent);
    }

    [Fact]
    public async Task A_replacement_cannot_be_sent_twice()
    {
        var (setup, person, _, words) = await WithWordsAsync();
        var reborn = new TestIdentity(person.UserId).NewDevice();
        var next = new TestAuthority();
        var challenge = await setup.Auth.BeginAsync(person.UserId, default);
        var request = new CompleteAuthRequest(person.UserId, reborn.DeviceId, challenge.Nonce,
            reborn.SignChallenge(ServerKey, challenge.Nonce), reborn.Certificate, null, CodeAt(setup),
            IdentityReplacement: new IdentityReplacementProof(
                words.Sign(next.Public.ReplacementBytes(ServerKey, person.UserId, challenge.Nonce, reborn.Certificate)), next.Public));

        await setup.Auth.CompleteAsync(request, default);

        Assert.Equal("invalid_challenge", await RefusalAsync(() => setup.Auth.CompleteAsync(request, default)));
        // A client that lost the answer signs in as the new device.
        await setup.SignInAsync(reborn, withCertificate: false);
    }

    [Fact]
    public async Task The_words_alone_are_not_enough_when_there_is_an_authenticator()
    {
        var (setup, person, phone, words) = await WithWordsAsync("ABCD1234");
        Task<SessionResponse> TryAsync(string? code) =>
            ReplaceAsync(setup, new TestIdentity(person.UserId).NewDevice(), words, new TestAuthority(), code);

        Assert.Equal("authenticator_required", await RefusalAsync(() => TryAsync(null)));
        for (var i = 0; i < 5; i++)
            Assert.Equal("invalid_authenticator_code", await RefusalAsync(() => TryAsync("nonsense")));
        Assert.Equal("authenticator_locked", await RefusalAsync(() => TryAsync(CodeAt(setup))));
        Assert.True(setup.Sessions.TryValidate(phone.Token, out _));

        setup.Clock.Now += TimeSpan.FromMinutes(16);
        await TryAsync("abcd-1234");
    }

    [Fact]
    public async Task A_stolen_device_cannot_lock_the_owner_out_with_wrong_codes()
    {
        var (setup, person, _, words) = await WithWordsAsync();
        for (var i = 0; i < 6; i++)
            await RefusalAsync(() => setup.SignInAsync(person.NewDevice(), code: "nonsense"));

        await ReplaceAsync(setup, new TestIdentity(person.UserId).NewDevice(), words, new TestAuthority(), CodeAt(setup));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]
    public async Task A_stolen_device_that_changes_the_authenticator_does_not_lock_the_owner_out(int changes)
    {
        var (setup, person, stolen, words) = await WithWordsAsync("ABCD1234");
        for (var i = 0; i < changes; i++)
        {
            setup.Clock.Now += TimeSpan.FromMinutes(1);
            await EnrollAsync(setup, stolen, (byte)(100 + i));
        }

        // The owner's own authenticator no longer adds a device, but still approves this.
        Assert.Equal("invalid_authenticator_code", await RefusalAsync(() => setup.SignInAsync(person.NewDevice(), code: CodeAt(setup))));
        await ReplaceAsync(setup, new TestIdentity(person.UserId).NewDevice(), words, new TestAuthority(), CodeAt(setup));
    }

    [Fact]
    public async Task A_displaced_authenticator_counts_for_thirty_days()
    {
        var (setup, person, phone, words) = await WithWordsAsync();
        await EnrollAsync(setup, phone, 100);
        setup.Clock.Now += TimeSpan.FromDays(31);

        Assert.Equal("invalid_authenticator_code", await RefusalAsync(() =>
            ReplaceAsync(setup, new TestIdentity(person.UserId).NewDevice(), words, new TestAuthority(), CodeAt(setup))));
    }

    [Fact]
    public async Task A_stolen_device_that_spends_the_current_and_next_steps_does_not_block_the_owners_replacement()
    {
        var (setup, person, _, words) = await WithWordsAsync();

        // The thief holds the secret: it adds devices with the current step and the next, spending both.
        await setup.SignInAsync(person.NewDevice(), code: CodeAt(setup));
        setup.Clock.Now += TimeSpan.FromSeconds(30);
        await setup.SignInAsync(person.NewDevice(), code: CodeAt(setup));

        // The owner's code for this step is spent, so adding a device is refused ...
        Assert.Equal("invalid_authenticator_code", await RefusalAsync(() => setup.SignInAsync(person.NewDevice(), code: CodeAt(setup))));

        // ... but replacing the identity is not: a wrong code is still refused, and the owner's code is not.
        Assert.Equal("invalid_authenticator_code", await RefusalAsync(() =>
            ReplaceAsync(setup, new TestIdentity(person.UserId).NewDevice(), words, new TestAuthority(), "nonsense")));
        await ReplaceAsync(setup, new TestIdentity(person.UserId).NewDevice(), words, new TestAuthority(), CodeAt(setup));
    }

    [Fact]
    public async Task An_authenticator_a_stolen_device_added_does_not_lock_out_an_owner_who_had_none()
    {
        var setup = await CreateAsync();
        var person = new TestIdentity();
        var stolen = setup.Live(await setup.SignInAsync(person.NewDevice(), Name()));
        var words = new TestAuthority();
        await setup.Security.PutRecoveryAuthorityAsync(stolen, words.Public, default);
        await EnrollAsync(setup, stolen, 100);

        await ReplaceAsync(setup, new TestIdentity(person.UserId).NewDevice(), words, new TestAuthority());
    }

    [Fact]
    public async Task An_authority_is_set_once_and_fetched_by_its_lookup_id()
    {
        var setup = await CreateAsync();
        var person = new TestIdentity();
        var phone = setup.Live(await setup.SignInAsync(person.NewDevice(), Name()));
        var words = new TestAuthority();
        Assert.Null(await setup.Security.GetRecoveryAuthorityLookupAsync(phone, default));
        Assert.Equal("device_required", await RefusalAsync(() =>
            setup.Security.PutRecoveryAuthorityAsync(Sessions.For(person.UserId), words.Public, default)));
        Assert.Equal("invalid_authority", await RefusalAsync(() =>
            setup.Security.PutRecoveryAuthorityAsync(phone, words.Public with { PublicKey = [1] }, default)));

        await setup.Security.PutRecoveryAuthorityAsync(phone, words.Public, default);

        Assert.Equal(words.Public.LookupId, await setup.Security.GetRecoveryAuthorityLookupAsync(phone, default));
        Assert.Equal("authority_exists", await RefusalAsync(() =>
            setup.Security.PutRecoveryAuthorityAsync(phone, new TestAuthority().Public, default)));
        var found = await setup.Security.GetRecoveryAuthorityAsync(words.Public.LookupId, default);
        Assert.Equal(person.UserId, found.UserId);
        Assert.Equal(words.Public.PublicKey, found.Authority.PublicKey);
        Assert.Equal("authority_not_found", await RefusalAsync(() =>
            setup.Security.GetRecoveryAuthorityAsync(new TestAuthority().Public.LookupId, default)));

        // Somebody else cannot take the name.
        var other = setup.Live(await setup.SignInAsync(new TestIdentity().NewDevice(), Name()));
        Assert.Equal("authority_exists", await RefusalAsync(() =>
            setup.Security.PutRecoveryAuthorityAsync(other, words.Public, default)));
    }

    private static Task RotateAsync(
        Setup setup, UserSession session, TestAuthority current, TestAuthority signer, TestAuthority next, string? code = null,
        RecoveryAuthority? sent = null) =>
        setup.Security.RotateRecoveryAuthorityAsync(session, sent ?? next.Public,
            signer.Sign(next.Public.RotationBytes(ServerKey, session.UserId, current.Public.PublicKey)), code, default);

    [Fact]
    public async Task New_words_take_over_with_the_old_ones_and_a_code_and_the_old_ones_stop_working()
    {
        var (setup, person, phone, words) = await WithWordsAsync();
        var next = new TestAuthority();

        Assert.Equal("authenticator_required", await RefusalAsync(() => RotateAsync(setup, phone, words, words, next)));
        Assert.Equal("invalid_authenticator_code",
            await RefusalAsync(() => RotateAsync(setup, phone, words, words, next, "000000")));
        Assert.Equal(words.Public.LookupId, await setup.Security.GetRecoveryAuthorityLookupAsync(phone, default));

        await RotateAsync(setup, phone, words, words, next, CodeAt(setup));

        Assert.Equal(next.Public.LookupId, await setup.Security.GetRecoveryAuthorityLookupAsync(phone, default));
        Assert.Equal("authority_not_found", await RefusalAsync(() =>
            setup.Security.GetRecoveryAuthorityAsync(words.Public.LookupId, default)));
        Assert.Equal("invalid_replacement", await RefusalAsync(() => ReplaceAsync(
            setup, new TestIdentity(person.UserId).NewDevice(), words, new TestAuthority(), CodeAt(setup))));
        // Sent again, it is refused: the authority it names is gone.
        Assert.Equal("invalid_rotation", await RefusalAsync(() => RotateAsync(setup, phone, words, words, next, CodeAt(setup))));

        await ReplaceAsync(setup, new TestIdentity(person.UserId).NewDevice(), next, new TestAuthority(), CodeAt(setup));
    }

    [Fact]
    public async Task A_stolen_device_without_the_words_cannot_change_them()
    {
        var (setup, _, phone, words) = await WithWordsAsync();
        var (thiefs, code) = (new TestAuthority(), CodeAt(setup));

        Assert.Equal("invalid_rotation", await RefusalAsync(() => RotateAsync(setup, phone, words, thiefs, thiefs, code)));
        // The owner's signature for other words does not carry somebody else's.
        Assert.Equal("invalid_rotation", await RefusalAsync(() =>
            RotateAsync(setup, phone, words, words, new TestAuthority(), code, sent: thiefs.Public)));
        Assert.Equal("invalid_authority", await RefusalAsync(() =>
            RotateAsync(setup, phone, words, words, thiefs, code, sent: thiefs.Public with { SealedKey = [] })));
        Assert.Equal("device_required", await RefusalAsync(() =>
            RotateAsync(setup, Sessions.For(phone.UserId), words, words, thiefs, code)));
        Assert.Equal(words.Public.LookupId, await setup.Security.GetRecoveryAuthorityLookupAsync(phone, default));

        // Nor can a device taken off the account, with words it learned.
        await setup.Devices.RevokeDeviceAsync(phone, new RevokeDeviceRequest(phone.DeviceId!.Value), default);
        Assert.Equal("invalid_session", await RefusalAsync(() => RotateAsync(setup, phone, words, words, thiefs, code)));
    }

    [Fact]
    public async Task Words_can_only_be_changed_where_there_are_some_and_not_to_a_name_that_is_taken()
    {
        var setup = await CreateAsync();
        var phone = setup.Live(await setup.SignInAsync(new TestIdentity().NewDevice(), Name()));
        var other = setup.Live(await setup.SignInAsync(new TestIdentity().NewDevice(), Name()));
        var (words, theirs) = (new TestAuthority(), new TestAuthority());
        Assert.Equal("invalid_rotation", await RefusalAsync(() => RotateAsync(setup, phone, words, words, new TestAuthority())));

        await setup.Security.PutRecoveryAuthorityAsync(phone, words.Public, default);
        await setup.Security.PutRecoveryAuthorityAsync(other, theirs.Public, default);
        Assert.Equal("authority_exists", await RefusalAsync(() => RotateAsync(setup, phone, words, words, theirs)));
        Assert.Equal(words.Public.LookupId, await setup.Security.GetRecoveryAuthorityLookupAsync(phone, default));

        // Without an authenticator the words alone do, as they do for replacing the identity.
        await RotateAsync(setup, phone, words, words, new TestAuthority());
    }

    [Fact]
    public async Task A_swap_that_fails_part_way_changes_nothing()
    {
        var (setup, person, phone, words) = await WithWordsAsync();
        var next = new TestAuthority();

        // The old identity had a device with this id, which is found out only when the new one is added.
        var reborn = new TestIdentity(person.UserId).NewDevice();
        var now = setup.Clock.Now;
        var swapped = await setup.Replacements.TrySwapAsync(
            new IdentitySwap(
                new UserIdentityRecord(person.UserId, new byte[32], now, now, IdentityResetReason.RecoveryWords),
                new DeviceRecord(person.UserId, phone.DeviceId!.Value, new byte[32], reborn.Certificate, now, null),
                words.Public.PublicKey, new RecoveryAuthorityRecord(person.UserId, next.Public, now)),
            default);

        Assert.False(swapped);
        Assert.Equal(words.Public.LookupId, await setup.Security.GetRecoveryAuthorityLookupAsync(phone, default));
        Assert.True((await setup.Security.GetAuthenticatorStatusAsync(phone, default)).Enabled);
        await setup.SignInAsync(person.NewDevice(), code: CodeAt(setup));
    }

    [Fact]
    public async Task A_request_a_stolen_device_had_under_way_is_not_written_after_the_swap()
    {
        var (setup, person, stolen, words) = await WithWordsAsync();
        await ReplaceAsync(setup, new TestIdentity(person.UserId).NewDevice(), words, new TestAuthority(), CodeAt(setup));

        // The session object outlives the session, as it does in a request that was already running.
        Assert.Equal("invalid_session", await RefusalAsync(() => EnrollAsync(setup, stolen, 100)));
        Assert.Equal("invalid_session", await RefusalAsync(() => setup.Security.PutVaultAsync(
            stolen, new PutIdentityVaultRequest(LookupId, [1], [2]), default)));
    }

    [Fact]
    public async Task A_removed_member_cannot_replace_and_one_who_left_comes_back_by_it()
    {
        var gate = new Gate();
        var setup = await CreateAsync(admission: gate);
        var person = new TestIdentity();
        var phone = setup.Live(await setup.SignInAsync(person.NewDevice(), Name()));
        var words = new TestAuthority();
        await setup.Security.PutRecoveryAuthorityAsync(phone, words.Public, default);
        Task<SessionResponse> TryAsync() =>
            ReplaceAsync(setup, new TestIdentity(person.UserId).NewDevice(), words, new TestAuthority());

        var account = (await setup.Users.FindByIdAsync(person.UserId, default))!;
        await setup.Users.UpdateAsync(account with { Status = UserStatus.Removed }, default);
        Assert.Equal("invalid_replacement", await RefusalAsync(TryAsync));

        // Banned after leaving: refused before the identity is touched.
        await setup.Users.UpdateAsync(account with { Status = UserStatus.LeftDataPreserved }, default);
        gate.Refuse = _ => "banned";
        Assert.Equal("banned", await RefusalAsync(TryAsync));
        Assert.DoesNotContain(setup.Events.Published, e => e.Data is IdentityResetEvent);

        gate.Refuse = _ => null;
        await TryAsync();
        Assert.Equal(UserStatus.Active, (await setup.Users.FindByIdAsync(person.UserId, default))!.Status);
    }

    [Fact]
    public async Task A_claim_drops_the_authority_and_says_why_the_key_changed()
    {
        var (setup, person, _, words) = await WithWordsAsync();
        var username = (await setup.Users.FindByIdAsync(person.UserId, default))!.Username!;
        var claim = await setup.Claims.IssueAsync(username, default);
        var session = setup.Live(await setup.SignInAsync(new TestIdentity(person.UserId).NewDevice(), claim: claim.Code));

        Assert.Null(await setup.Security.GetRecoveryAuthorityLookupAsync(session, default));
        Assert.Equal("invalid_replacement", await RefusalAsync(() =>
            ReplaceAsync(setup, new TestIdentity(person.UserId).NewDevice(), words, new TestAuthority())));
        Assert.Equal(IdentityResetReason.Claimed, Assert.Single((await setup.Devices.ListDevicesAsync(
            session, new ListDevicesRequest([person.UserId]), default)).Users).ResetReason);
    }

    [Fact]
    public async Task Erasing_the_account_and_registering_the_id_again_does_not_take_the_authority_from_the_owner()
    {
        var (setup, person, _, words) = await WithWordsAsync();
        var account = (await setup.Users.FindByIdAsync(person.UserId, default))!;

        // The thief erases the account; the identity key stays, so the old root can register the id again.
        await setup.Users.UpdateAsync(account.AsErased(setup.Clock.Now), default);
        await setup.Devices.EraseAsync(person.UserId, default, keepIdentityKey: true);
        var ownersCode = CodeAt(setup);

        // Still erased: a replacement is refused, and the lookup tells no more than for any other non-active account.
        Assert.Equal("invalid_replacement", await RefusalAsync(() =>
            ReplaceAsync(setup, new TestIdentity(person.UserId).NewDevice(), words, new TestAuthority(), ownersCode)));
        Assert.Equal("authority_not_found", await RefusalAsync(() =>
            setup.Security.GetRecoveryAuthorityAsync(words.Public.LookupId, default)));

        var again = setup.Live(await setup.SignInAsync(person.NewDevice(), Name()));
        Assert.Equal(words.Public.LookupId, await setup.Security.GetRecoveryAuthorityLookupAsync(again, default));
        Assert.Equal("authority_exists", await RefusalAsync(() =>
            setup.Security.PutRecoveryAuthorityAsync(again, new TestAuthority().Public, default)));

        // The thief sets their own authenticator on the account.
        await EnrollAsync(setup, again, 100);
        Assert.True((await setup.Security.GetAuthenticatorStatusAsync(again, default)).Enabled);

        // The owner's words and the owner's old code still replace the identity.
        var session = setup.Live(await ReplaceAsync(
            setup, new TestIdentity(person.UserId).NewDevice(), words, new TestAuthority(), ownersCode));
        Assert.Equal(UserStatus.Active, (await setup.Users.FindByIdAsync(person.UserId, default))!.Status);
        Assert.False((await setup.Security.GetAuthenticatorStatusAsync(session, default)).Enabled);
    }

    [Fact]
    public async Task Erasing_keeps_the_oldest_five_displaced_authenticators_and_a_claim_drops_everything()
    {
        var (setup, person, phone, words) = await WithWordsAsync();
        for (byte fill = 100; fill < 108; fill++)
        {
            await EnrollAsync(setup, phone, fill);
            setup.Clock.Now += TimeSpan.FromSeconds(30);
        }

        var displaced = await setup.Replacements.ListDisplacedAsync(person.UserId, default);
        Assert.Equal(5, displaced.Count);
        var account = (await setup.Users.FindByIdAsync(person.UserId, default))!;
        await setup.Users.UpdateAsync(account.AsErased(setup.Clock.Now), default);
        await setup.Devices.EraseAsync(person.UserId, default, keepIdentityKey: true);

        Assert.Equal(displaced.Select(d => d.DisplacedAtUtc), (await setup.Replacements.ListDisplacedAsync(person.UserId, default))
            .Select(d => d.DisplacedAtUtc));
        Assert.NotNull(await setup.Replacements.FindAuthorityAsync(person.UserId, default));

        // Whereas dropping the identity key (a claim) drops the authority and every displaced authenticator.
        await setup.Devices.EraseAsync(person.UserId, default);
        Assert.Null(await setup.Replacements.FindAuthorityAsync(person.UserId, default));
        Assert.Empty(await setup.Replacements.ListDisplacedAsync(person.UserId, default));
    }

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task The_store_swaps_everything_on_every_database(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var (devices, store) = (driver.CreateDeviceStore(options), driver.CreateIdentityReplacementStore(options));
        var authenticators = driver.CreateAuthenticatorStore(options);
        var (userId, now) = (Guid.NewGuid(), new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc));
        var (current, next) = (new TestAuthority().Public, new TestAuthority().Public);
        DeviceRecord Device() => new(userId, Guid.NewGuid(), new byte[32], [1], now, null);
        var (old, fresh) = (Device(), Device());

        await devices.TryCreateIdentityAsync(new UserIdentityRecord(userId, new byte[32], now), default);
        await devices.AddDeviceAsync(old, default);
        var authenticator = new AuthenticatorRecord(userId, new byte[20], ["AB", "CD"], 7, now);
        await authenticators.PutAsync(authenticator, default);
        Assert.True(await store.TryAddAuthorityAsync(new RecoveryAuthorityRecord(userId, current, now), default));
        Assert.False(await store.TryAddAuthorityAsync(new RecoveryAuthorityRecord(userId, next, now), default));
        var earlier = current;
        current = new TestAuthority().Public;
        Assert.False(await store.TryRotateAuthorityAsync(
            next.PublicKey, new RecoveryAuthorityRecord(userId, current, now), default));
        Assert.True(await store.TryRotateAuthorityAsync(
            earlier.PublicKey, new RecoveryAuthorityRecord(userId, current, now), default));
        Assert.Null(await store.FindAuthorityByLookupAsync(earlier.LookupId, default));
        Assert.Equal(current.SealedKey, (await store.FindAuthorityAsync(userId, default))!.Authority.SealedKey);
        await store.AddDisplacedAsync(new DisplacedAuthenticatorRecord(userId, null, now), default);
        await store.AddDisplacedAsync(new DisplacedAuthenticatorRecord(userId, authenticator, now.AddMinutes(1)), default);
        var displaced = await store.ListDisplacedAsync(userId, default);
        Assert.Null(displaced[0].Authenticator);
        Assert.Equal(["AB", "CD"], displaced[1].Authenticator!.BackupCodeHashes);

        var swap = new IdentitySwap(
            new UserIdentityRecord(userId, [.. Enumerable.Repeat((byte)9, 32)], now, now, IdentityResetReason.RecoveryWords),
            fresh, current.PublicKey, new RecoveryAuthorityRecord(userId, next, now));
        Assert.True(await store.TrySwapAsync(swap, default));
        Assert.False(await store.TrySwapAsync(swap, default));

        var identity = (await devices.FindIdentityAsync(userId, default))!;
        Assert.Equal((9, now, IdentityResetReason.RecoveryWords), ((int)identity.IdentityKey[0], identity.ResetAtUtc, identity.ResetReason));
        Assert.Equal(fresh.DeviceId, Assert.Single(await devices.ListDevicesAsync([userId], false, default)).DeviceId);
        Assert.Null(await authenticators.FindAsync(userId, default));
        Assert.Empty(await store.ListDisplacedAsync(userId, default));
        Assert.Equal(next.LookupId, (await store.FindAuthorityAsync(userId, default))!.Authority.LookupId);
        await store.DeleteAllAsync(userId, default);
        Assert.Null(await store.FindAuthorityByLookupAsync(next.LookupId, default));
    }

    /// <summary>Made by <c>print_replacement_fixture</c> in RaindropCrypto's session tests.</summary>
    [Fact]
    public void A_replacement_the_rust_core_signed_verifies()
    {
        var bytes = Fixtures.Load("identity_replacement");
        var at = 0;
        byte[] Take(int count) => bytes[at..(at += count)];
        byte[] TakeField() => Take(BinaryPrimitives.ReadUInt16BigEndian(Take(2)));

        var (key, certificate, nonce) = (Take(32), TakeField(), Take(32));
        var next = new RecoveryAuthority(Encoding.ASCII.GetString(Take(32)), Take(32), TakeField());
        var signature = Take(64);
        Assert.Equal(bytes.Length, at);

        Assert.True(next.IsWellFormed);
        var signed = next.ReplacementBytes(ServerKey, DeviceCertificate.Parse(certificate).UserId, nonce, certificate);
        Assert.True(Ed25519Signatures.Verify(key, signed, signature));
    }

    /// <summary>Made by <c>print_rotation_fixture</c> in RaindropCrypto's session tests.</summary>
    [Fact]
    public void A_rotation_the_rust_core_signed_verifies()
    {
        var bytes = Fixtures.Load("authority_rotation");
        var at = 0;
        byte[] Take(int count) => bytes[at..(at += count)];

        var key = Take(32);
        var next = new RecoveryAuthority(
            Encoding.ASCII.GetString(Take(32)), Take(32), Take(BinaryPrimitives.ReadUInt16BigEndian(Take(2))));
        var signature = Take(64);
        Assert.Equal(bytes.Length, at);

        Assert.True(next.IsWellFormed);
        var signed = next.RotationBytes(ServerKey, Guid.Parse("7c9e6679-7425-40de-944b-e07fc1f90ae7"), key);
        Assert.True(Ed25519Signatures.Verify(key, signed, signature));
    }

    private static CompleteAuthRequest ReplacementRequest(
        TestIdentity person, TestDevice reborn, AuthChallengeResponse challenge, TestAuthority words, TestAuthority next) =>
        new(person.UserId, reborn.DeviceId, challenge.Nonce, reborn.SignChallenge(ServerKey, challenge.Nonce),
            reborn.Certificate, null, IdentityReplacement: new IdentityReplacementProof(
                words.Sign(next.Public.ReplacementBytes(ServerKey, person.UserId, challenge.Nonce, reborn.Certificate)), next.Public));

    [Fact]
    public async Task A_caller_who_hangs_up_during_clean_up_still_ends_every_old_session()
    {
        using var cts = new CancellationTokenSource();
        var setup = await CreateAsync(listener: new CallbackDeviceListener((_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }));
        var person = new TestIdentity();
        var laptop = setup.Live(await setup.SignInAsync(person.NewDevice(), Name()));
        setup.Clock.Now += TimeSpan.FromMinutes(1);
        var thief = setup.Live(await setup.SignInAsync(person.NewDevice()));
        var words = new TestAuthority();
        await setup.Security.PutRecoveryAuthorityAsync(laptop, words.Public, default);

        var reborn = new TestIdentity(person.UserId).NewDevice();
        var challenge = await setup.Auth.BeginAsync(person.UserId, default);
        await setup.Auth.CompleteAsync(ReplacementRequest(person, reborn, challenge, words, new TestAuthority()), cts.Token);

        Assert.False(setup.Sessions.TryValidate(laptop.Token, out _));
        Assert.False(setup.Sessions.TryValidate(thief.Token, out _));
        Assert.Contains(setup.Events.Published, e => e.Data is IdentityResetEvent { Reason: IdentityResetReason.RecoveryWords });
    }

    [Fact]
    public async Task A_swap_that_commits_and_then_fails_still_ends_every_session()
    {
        var setup = await CreateAsync(wrapReplacements: inner => new CommitThenThrowStore(inner));
        var person = new TestIdentity();
        var laptop = setup.Live(await setup.SignInAsync(person.NewDevice(), Name()));
        setup.Clock.Now += TimeSpan.FromMinutes(1);
        var thief = setup.Live(await setup.SignInAsync(person.NewDevice()));
        var words = new TestAuthority();
        await setup.Security.PutRecoveryAuthorityAsync(laptop, words.Public, default);

        var reborn = new TestIdentity(person.UserId).NewDevice();
        var challenge = await setup.Auth.BeginAsync(person.UserId, default);
        await Assert.ThrowsAsync<IOException>(() => setup.Auth.CompleteAsync(
            ReplacementRequest(person, reborn, challenge, words, new TestAuthority()), default));

        Assert.False(setup.Sessions.TryValidate(laptop.Token, out _));
        Assert.False(setup.Sessions.TryValidate(thief.Token, out _));
    }

    [Fact]
    public async Task A_claim_whose_caller_hangs_up_after_the_code_is_spent_still_completes()
    {
        using var cts = new CancellationTokenSource();
        var setup = await CreateAsync(listener: new CallbackDeviceListener((_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }));
        var person = new TestIdentity();
        var name = Name();
        var old = setup.Live(await setup.SignInAsync(person.NewDevice(), name));
        var claim = await setup.Claims.IssueAsync(name, default);

        var reborn = new TestIdentity(person.UserId).NewDevice();
        var challenge = await setup.Auth.BeginAsync(person.UserId, default);
        var session = await setup.Auth.CompleteAsync(
            new CompleteAuthRequest(person.UserId, reborn.DeviceId, challenge.Nonce,
                reborn.SignChallenge(ServerKey, challenge.Nonce), reborn.Certificate, null, null, claim.Code),
            cts.Token);

        Assert.False(setup.Sessions.TryValidate(old.Token, out _));
        Assert.Equal(reborn.DeviceId, setup.Live(session).DeviceId);
        Assert.Contains(setup.Events.Published, e => e.Data is IdentityResetEvent { Reason: IdentityResetReason.Claimed });
    }
}
