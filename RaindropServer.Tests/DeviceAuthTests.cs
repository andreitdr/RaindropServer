using System.Buffers.Binary;
using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using RaindropServer.E2ee;
using RaindropServer.Security;
using RaindropServer.Users;

namespace RaindropServer.Tests;

/// <summary>
/// A person's identity key and one of their devices, built the way the Rust core builds them, so a
/// test can sign what a real client would.
/// </summary>
public sealed class TestIdentity
{
    private readonly Ed25519PrivateKeyParameters _identity = new(new SecureRandom());

    public TestIdentity(Guid? userId = null) => UserId = userId ?? Guid.NewGuid();

    public Guid UserId { get; }

    public TestDevice NewDevice() => new(this, new Ed25519PrivateKeyParameters(new SecureRandom()));

    internal byte[] Certify(Guid deviceId, byte[] deviceKey)
    {
        var identityKey = _identity.GeneratePublicKey().GetEncoded();
        var body = new List<byte>();
        Field(body, Encoding.UTF8.GetBytes(UserId.ToString("D")));
        Field(body, Encoding.UTF8.GetBytes(deviceId.ToString("D")));
        Field(body, deviceKey);
        Field(body, identityKey);
        var created = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(created, 1_700_000_000);
        body.AddRange(created);

        var signature = TestDevice.Sign(_identity, [.. "raindrop/device-certificate/v1\n"u8, 1, .. body]);
        Field(body, signature);
        return [1, .. body];
    }

    private static void Field(List<byte> output, byte[] field)
    {
        var length = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)field.Length);
        output.AddRange(length);
        output.AddRange(field);
    }
}

public sealed class TestDevice
{
    private readonly Ed25519PrivateKeyParameters _key;

    internal TestDevice(TestIdentity owner, Ed25519PrivateKeyParameters key)
    {
        _key = key;
        Owner = owner;
        Certificate = owner.Certify(DeviceId, key.GeneratePublicKey().GetEncoded());
    }

    public TestIdentity Owner { get; }
    public Guid DeviceId { get; } = Guid.NewGuid();
    public byte[] Certificate { get; }

    public byte[] SignChallenge(byte[] serverKey, byte[] nonce) =>
        Sign(_key, DeviceAuthService.SignedBytes(serverKey, nonce));

    internal static byte[] Sign(Ed25519PrivateKeyParameters key, byte[] message)
    {
        var signer = new Ed25519Signer();
        signer.Init(true, key);
        signer.BlockUpdate(message, 0, message.Length);
        return signer.GenerateSignature();
    }
}

/// <summary>A clock a test moves by hand.</summary>
public sealed class AuthClock : TimeProvider
{
    public DateTime Now { get; set; } = new(2026, 11, 14, 12, 0, 0, DateTimeKind.Utc);

    public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
}

public partial class DeviceAuthTests
{
    private static readonly byte[] ServerKey = [0x04, .. Enumerable.Repeat((byte)7, 64)];

    private sealed record Setup(
        DeviceAuthService Auth, DeviceService Devices, IUserStore Users, InMemorySessionStore Sessions,
        AccountSecurityService Security, AuthClock Clock, RecordingPublisher Events, AccountClaimService Claims,
        IIdentityReplacementStore Replacements)
    {
        public UserSession Live(SessionResponse session) =>
            Sessions.TryValidate(session.Token, out var live) ? live : throw new InvalidOperationException("no session");

        public async Task<SessionResponse> SignInAsync(
            TestDevice device, string? username = null, bool withCertificate = true, byte[]? serverKey = null,
            string? code = null, string? claim = null)
        {
            var challenge = await Auth.BeginAsync(device.Owner.UserId, default);
            return await Auth.CompleteAsync(
                new CompleteAuthRequest(
                    device.Owner.UserId, device.DeviceId, challenge.Nonce,
                    device.SignChallenge(serverKey ?? ServerKey, challenge.Nonce),
                    withCertificate ? device.Certificate : null, username, code, claim),
                default);
        }

        public async Task<PendingRecovery> RequestRecoveryAsync(TestDevice device)
        {
            var challenge = await Auth.BeginAsync(device.Owner.UserId, default);
            return await Auth.RequestRecoveryAsync(
                new RequestRecoveryRequest(
                    device.Owner.UserId, device.DeviceId, challenge.Nonce,
                    device.SignChallenge(ServerKey, challenge.Nonce), device.Certificate),
                default);
        }

        /// <summary>The waits the last recovery event announced.</summary>
        public IReadOnlyList<PendingRecovery>? LastRecoveryEvent() =>
            Events.Published.LastOrDefault(e => e.Type == E2eeEventTypes.RecoveryChanged).Data is RecoveryChangedEvent changed
                ? changed.Recoveries
                : null;
    }

    /// <summary>An admission policy a test opens and closes.</summary>
    private sealed class Gate : IAdmissionPolicy
    {
        public Func<AdmissionRequest, string?> Refuse { get; set; } = _ => null;

        public Task AdmitAsync(AdmissionRequest request, CancellationToken cancellationToken) =>
            Refuse(request) is { } code ? throw ApiException.Forbidden(code, "Not now.") : Task.CompletedTask;
    }

    private static async Task<Setup> CreateAsync(
        TimeSpan? recoveryWait = null, IAdmissionPolicy? admission = null, IDeviceListener? listener = null,
        Func<IIdentityReplacementStore, IIdentityReplacementStore>? wrapReplacements = null)
    {
        var (driver, options) = await TestDatabases.OpenAsync("sqlite");
        var users = driver.CreateUserStore(options);
        var userOptions = new UserOptions();
        var sessions = new InMemorySessionStore(userOptions);
        var e2ee = new E2eeOptions();
        if (recoveryWait is { } wait)
            e2ee.RecoveryWait = wait;
        var events = new RecordingPublisher();
        var deviceStore = driver.CreateDeviceStore(options);

        var replacements = driver.CreateIdentityReplacementStore(options);
        var gate = new AccountGate();
        var clock = new AuthClock();
        var identity = new ServerIdentity(ServerIdentity.CurrentProtocolVersion, null, ServerKey);
        var security = new AccountSecurityService(
            driver.CreateIdentityVaultStore(options), driver.CreateAuthenticatorStore(options),
            driver.CreateRecoveryStore(options), replacements, deviceStore, gate, users, new InMemoryPairingRelay(e2ee, clock), events, identity, e2ee, clock);
        var devices = new DeviceService(
            deviceStore, users, sessions, events, e2ee, deviceListeners: listener is null ? [security] : [security, listener]);
        var accounts = new UserService(users, sessions, userOptions, events,
            admission: admission is null ? null : [admission]);
        var claims = new AccountClaimService(users, e2ee, clock);

        return new Setup(
            new DeviceAuthService(users, deviceStore, accounts, devices, security, claims, wrapReplacements?.Invoke(replacements) ?? replacements, gate, identity, e2ee, clock),
            devices, users, sessions, security, clock, events, claims, replacements);
    }

    private static string Name() => $"u{Guid.NewGuid():N}"[..20];

    private static async Task<string> RefusalAsync(Func<Task> call) =>
        (await Assert.ThrowsAsync<ApiException>(call)).Code;

    [Fact]
    public async Task A_first_device_registers_the_account_and_gets_a_session_bound_to_it()
    {
        var setup = await CreateAsync();
        var phone = new TestIdentity().NewDevice();

        var session = await setup.SignInAsync(phone, Name());

        Assert.True(setup.Sessions.TryValidate(session.Token, out var live));
        Assert.Equal(phone.Owner.UserId, live.UserId);
        Assert.Equal(phone.DeviceId, live.DeviceId);

        var account = await setup.Users.FindByIdAsync(phone.Owner.UserId, default);
        Assert.Equal(UserStatus.Active, account!.Status);
    }

    [Fact]
    public async Task A_removed_member_signs_in_with_no_device_until_the_door_opens_again()
    {
        var gate = new Gate();
        var setup = await CreateAsync(admission: gate);
        var person = new TestIdentity();
        var phone = person.NewDevice();
        await setup.SignInAsync(phone, Name());

        var account = await setup.Users.FindByIdAsync(person.UserId, default);
        await setup.Users.UpdateAsync(account! with { Status = UserStatus.Removed }, default);
        gate.Refuse = request => request.Kind == AdmissionKind.Returning ? "banned" : null;

        Assert.Equal("banned", await RefusalAsync(() => setup.SignInAsync(phone, withCertificate: false)));

        // Refused before anything is added to the account, a new device included.
        Assert.Equal("banned", await RefusalAsync(() => setup.SignInAsync(person.NewDevice())));

        gate.Refuse = _ => null;
        await setup.SignInAsync(phone, withCertificate: false);
        Assert.Equal(UserStatus.Active, (await setup.Users.FindByIdAsync(person.UserId, default))!.Status);
    }

    [Fact]
    public async Task A_new_account_the_door_refuses_is_never_written()
    {
        var setup = await CreateAsync(admission: new Gate { Refuse = _ => "invite_required" });
        var phone = new TestIdentity().NewDevice();

        Assert.Equal("invite_required", await RefusalAsync(() => setup.SignInAsync(phone, Name())));
        Assert.Null(await setup.Users.FindByIdAsync(phone.Owner.UserId, default));
    }

    [Fact]
    public async Task A_registered_device_signs_in_again_with_its_signature_alone()
    {
        var setup = await CreateAsync();
        var phone = new TestIdentity().NewDevice();
        await setup.SignInAsync(phone, Name());

        var again = await setup.SignInAsync(phone, withCertificate: false);

        Assert.True(setup.Sessions.IsActive(again.Token));
    }

    [Fact]
    public async Task A_second_device_of_the_same_identity_joins_the_account_by_its_certificate()
    {
        var setup = await CreateAsync();
        var person = new TestIdentity();
        var first = await setup.SignInAsync(person.NewDevice(), Name());

        var laptop = person.NewDevice();
        var second = await setup.SignInAsync(laptop);

        // Both stay signed in: a new device does not push the old one out.
        Assert.True(setup.Sessions.IsActive(first.Token));
        Assert.True(setup.Sessions.TryValidate(second.Token, out var live));
        Assert.Equal(laptop.DeviceId, live.DeviceId);
    }

    [Fact]
    public async Task Somebody_elses_identity_cannot_add_a_device_to_the_account()
    {
        var setup = await CreateAsync();
        var owner = new TestIdentity();
        await setup.SignInAsync(owner.NewDevice(), Name());

        // A certificate naming the owner's UUID but signed by another identity key.
        var impostor = new TestIdentity(owner.UserId);

        Assert.Equal("identity_mismatch", await RefusalAsync(() => setup.SignInAsync(impostor.NewDevice())));
    }

    [Fact]
    public async Task A_challenge_is_good_once_for_one_user_and_one_server()
    {
        var setup = await CreateAsync();
        var phone = new TestIdentity().NewDevice();
        await setup.SignInAsync(phone, Name());

        var challenge = await setup.Auth.BeginAsync(phone.Owner.UserId, default);
        var request = new CompleteAuthRequest(
            phone.Owner.UserId, phone.DeviceId, challenge.Nonce,
            phone.SignChallenge(ServerKey, challenge.Nonce), null, null);

        await setup.Auth.CompleteAsync(request, default);
        Assert.Equal("invalid_challenge", await RefusalAsync(() => setup.Auth.CompleteAsync(request, default)));

        // A signature made for another server's key is of no use here.
        byte[] otherServer = [0x04, .. Enumerable.Repeat((byte)9, 64)];
        Assert.Equal("invalid_credentials",
            await RefusalAsync(() => setup.SignInAsync(phone, withCertificate: false, serverKey: otherServer)));

        // Nor is a nonce issued for somebody else.
        var stranger = await setup.Auth.BeginAsync(Guid.NewGuid(), default);
        Assert.Equal("invalid_challenge", await RefusalAsync(() => setup.Auth.CompleteAsync(
            request with { Nonce = stranger.Nonce, Signature = phone.SignChallenge(ServerKey, stranger.Nonce) }, default)));
    }

    [Fact]
    public async Task An_unknown_device_without_a_certificate_and_an_unknown_account_are_refused_alike()
    {
        var setup = await CreateAsync();
        var person = new TestIdentity();
        await setup.SignInAsync(person.NewDevice(), Name());

        Assert.Equal("invalid_credentials",
            await RefusalAsync(() => setup.SignInAsync(person.NewDevice(), withCertificate: false)));
        Assert.Equal("invalid_credentials",
            await RefusalAsync(() => setup.SignInAsync(new TestIdentity().NewDevice(), withCertificate: false)));
    }

    [Fact]
    public async Task A_revoked_device_cannot_sign_in_even_with_its_certificate()
    {
        var setup = await CreateAsync();
        var person = new TestIdentity();
        var phone = person.NewDevice();
        var laptop = person.NewDevice();
        await setup.SignInAsync(phone, Name());
        var laptopSession = await setup.SignInAsync(laptop);

        setup.Sessions.TryValidate(laptopSession.Token, out var bound);
        await setup.Devices.RevokeDeviceAsync(bound, new RevokeDeviceRequest(phone.DeviceId), default);

        Assert.Equal("device_exists", await RefusalAsync(() => setup.SignInAsync(phone)));
        Assert.Equal("invalid_credentials", await RefusalAsync(() => setup.SignInAsync(phone, withCertificate: false)));
    }

    [Fact]
    public async Task An_account_that_never_had_a_device_cannot_be_claimed_by_a_certificate()
    {
        var setup = await CreateAsync();
        var attacker = new TestIdentity();
        await Sessions.ActiveUserAsync(setup.Users, attacker.UserId);

        Assert.Equal("invalid_credentials", await RefusalAsync(() => setup.SignInAsync(attacker.NewDevice())));
    }

    [Fact]
    public async Task Registering_needs_a_free_username_and_leaves_nothing_behind_when_refused()
    {
        var setup = await CreateAsync();
        var taken = Name();
        await setup.SignInAsync(new TestIdentity().NewDevice(), taken);

        var late = new TestIdentity().NewDevice();
        Assert.Equal("username_taken", await RefusalAsync(() => setup.SignInAsync(late, taken)));
        Assert.Null(await setup.Users.FindByIdAsync(late.Owner.UserId, default));

        await setup.SignInAsync(late, Name());
    }

    [Fact]
    public async Task A_device_made_by_the_rust_core_signs_in()
    {
        // certificate_len: u16 | certificate | nonce: 32 | signature: 64, written by the Rust core's
        // `print_auth_fixture` for this test's server key. This is the one check that the two
        // implementations of the signed bytes agree.
        var fixture = Fixtures.Load("auth_signature");
        var length = BinaryPrimitives.ReadUInt16BigEndian(fixture);
        var certificateBytes = fixture[2..(2 + length)];
        var nonce = fixture[(2 + length)..(2 + length + 32)];
        var signature = fixture[(2 + length + 32)..];

        var certificate = DeviceCertificate.Parse(certificateBytes);
        Assert.True(certificate.IsSignatureValid());
        Assert.True(Ed25519Signatures.Verify(
            certificate.DeviceSignatureKey, DeviceAuthService.SignedBytes(ServerKey, nonce), signature));

        // And the account id the core derived is one the server takes as a UUID.
        Assert.NotEqual(Guid.Empty, certificate.UserId);
        Assert.Equal(4, certificate.UserId.Version);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task An_account_leaves_from_a_bound_session_and_only_from_one()
    {
        var setup = await CreateAsync();
        var person = new TestIdentity();
        var phone = setup.Live(await setup.SignInAsync(person.NewDevice(), Name()));
        var accounts = new UserService(
            setup.Users, setup.Sessions, new UserOptions(), new RecordingPublisher());

        Assert.Equal("device_required", await RefusalAsync(() =>
            accounts.LeaveAsync(Sessions.For(person.UserId), new LeaveRequest(false), default)));

        await accounts.LeaveAsync(phone, new LeaveRequest(true), default);
        Assert.Equal(UserStatus.LeftDataPreserved, (await setup.Users.FindByIdAsync(person.UserId, default))!.Status);
    }

    // ── The authenticator ────────────────────────────────────────────────────

    private static readonly byte[] Secret = Enumerable.Range(1, 20).Select(i => (byte)i).ToArray();

    private static string CodeAt(Setup setup, int stepsFromNow = 0) =>
        Totp.Code(Secret, Totp.StepAt(setup.Clock.Now) + stepsFromNow);

    private static Task<(Setup Setup, TestIdentity Person, UserSession Phone)> WithAuthenticatorAsync(
        params string[] backupCodes) => WithAuthenticatorAsync(null, backupCodes);

    private static async Task<(Setup Setup, TestIdentity Person, UserSession Phone)> WithAuthenticatorAsync(
        TimeSpan? recoveryWait, params string[] backupCodes)
    {
        var setup = await CreateAsync(recoveryWait);
        var person = new TestIdentity();
        var phone = setup.Live(await setup.SignInAsync(person.NewDevice(), Name()));
        await setup.Security.EnrollAuthenticatorAsync(
            phone, new EnrollAuthenticatorRequest(Secret, CodeAt(setup), backupCodes), default);
        setup.Clock.Now += TimeSpan.FromMinutes(2);
        return (setup, person, phone);
    }

    [Fact]
    public void Totp_matches_the_rfc_6238_sha1_vectors()
    {
        var secret = Encoding.ASCII.GetBytes("12345678901234567890");
        // RFC 6238 appendix B lists eight digits; an authenticator shows the last six.
        Assert.Equal("287082", Totp.Code(secret, 59 / 30));
        Assert.Equal("081804", Totp.Code(secret, 1111111109 / 30));
        Assert.Equal("005924", Totp.Code(secret, 1234567890 / 30));
    }

    [Fact]
    public async Task A_new_device_needs_a_code_once_the_account_has_an_authenticator()
    {
        var (setup, person, _) = await WithAuthenticatorAsync();
        var laptop = person.NewDevice();

        Assert.Equal("authenticator_required", await RefusalAsync(() => setup.SignInAsync(laptop)));
        Assert.Equal("invalid_authenticator_code", await RefusalAsync(() => setup.SignInAsync(laptop, code: "000000")));

        await setup.SignInAsync(laptop, code: CodeAt(setup));

        // Registered now: it signs in again with no code, and no certificate.
        await setup.SignInAsync(laptop, withCertificate: false);
    }

    [Fact]
    public async Task A_code_adds_one_device_and_no_more()
    {
        var (setup, person, _) = await WithAuthenticatorAsync();
        var code = CodeAt(setup);

        await setup.SignInAsync(person.NewDevice(), code: code);
        Assert.Equal("invalid_authenticator_code", await RefusalAsync(() => setup.SignInAsync(person.NewDevice(), code: code)));

        // The code that proved the secret at enrolment was spent by it, too.
        var (fresh, owner, _) = await WithAuthenticatorAsync();
        fresh.Clock.Now -= TimeSpan.FromMinutes(2);
        Assert.Equal("invalid_authenticator_code",
            await RefusalAsync(() => fresh.SignInAsync(owner.NewDevice(), code: CodeAt(fresh))));
    }

    [Fact]
    public async Task A_backup_code_stands_in_for_the_authenticator_once()
    {
        var (setup, person, phone) = await WithAuthenticatorAsync("ABCD-EFGH-2345", "ZZZZ-YYYY-9876");

        await setup.SignInAsync(person.NewDevice(), code: "abcd efgh 2345");
        Assert.Equal("invalid_authenticator_code",
            await RefusalAsync(() => setup.SignInAsync(person.NewDevice(), code: "ABCD-EFGH-2345")));

        Assert.Equal(new AuthenticatorStatusResponse(true, 1),
            await setup.Security.GetAuthenticatorStatusAsync(phone, default));
    }

    [Fact]
    public async Task Wrong_codes_lock_the_account_out_of_adding_devices_for_a_while()
    {
        var (setup, person, _) = await WithAuthenticatorAsync();
        var laptop = person.NewDevice();

        for (var attempt = 0; attempt < 5; attempt++)
            Assert.Equal("invalid_authenticator_code", await RefusalAsync(() => setup.SignInAsync(laptop, code: "000000")));

        // Even the right code is refused now, so guessing on cannot pay off.
        Assert.Equal("authenticator_locked", await RefusalAsync(() => setup.SignInAsync(laptop, code: CodeAt(setup))));

        setup.Clock.Now += TimeSpan.FromMinutes(16);
        await setup.SignInAsync(laptop, code: CodeAt(setup));
    }

    [Fact]
    public async Task Only_the_identitys_holder_ever_gets_to_try_a_code()
    {
        var (setup, person, _) = await WithAuthenticatorAsync();

        // Signed by another identity key: refused before the authenticator is so much as mentioned.
        var impostor = new TestIdentity(person.UserId).NewDevice();
        Assert.Equal("identity_mismatch", await RefusalAsync(() => setup.SignInAsync(impostor)));
        Assert.Equal("identity_mismatch", await RefusalAsync(() => setup.SignInAsync(impostor, code: CodeAt(setup))));
    }

    [Fact]
    public async Task A_paired_device_replaces_a_lost_authenticator_without_the_old_one()
    {
        var (setup, person, phone) = await WithAuthenticatorAsync();
        var replacement = Enumerable.Range(50, 20).Select(i => (byte)i).ToArray();
        var newCode = Totp.Code(replacement, Totp.StepAt(setup.Clock.Now));

        // A session that is not bound to a device may not.
        Assert.Equal("device_required", await RefusalAsync(() => setup.Security.EnrollAuthenticatorAsync(
            Sessions.For(person.UserId), new EnrollAuthenticatorRequest(replacement, newCode, []), default)));
        Assert.Equal("invalid_authenticator_code", await RefusalAsync(() => setup.Security.EnrollAuthenticatorAsync(
            phone, new EnrollAuthenticatorRequest(replacement, "000000", []), default)));

        await setup.Security.EnrollAuthenticatorAsync(phone, new EnrollAuthenticatorRequest(replacement, newCode, []), default);
        setup.Clock.Now += TimeSpan.FromMinutes(2);

        Assert.Equal("invalid_authenticator_code",
            await RefusalAsync(() => setup.SignInAsync(person.NewDevice(), code: CodeAt(setup))));
        await setup.SignInAsync(person.NewDevice(), code: Totp.Code(replacement, Totp.StepAt(setup.Clock.Now)));

        await setup.Security.DisableAuthenticatorAsync(phone, default);
        await setup.SignInAsync(person.NewDevice());
    }

    // ── Recovering without the authenticator ─────────────────────────────────

    [Fact]
    public async Task A_device_that_waits_out_its_recovery_gets_in_without_a_code()
    {
        var (setup, person, phone) = await WithAuthenticatorAsync();
        var laptop = person.NewDevice();
        var started = setup.Clock.Now;

        var recovery = await setup.RequestRecoveryAsync(laptop);
        Assert.Equal(laptop.DeviceId, recovery.DeviceId);
        Assert.Equal(started + TimeSpan.FromDays(7), recovery.EligibleAtUtc);

        // The account is told, and only the account.
        var announced = Assert.Single(setup.Events.Published, e => e.Type == E2eeEventTypes.RecoveryChanged);
        Assert.NotNull(announced.Audience);
        Assert.True(await announced.Audience!(person.UserId, default));
        Assert.False(await announced.Audience(Guid.NewGuid(), default));
        Assert.Equal([recovery], setup.LastRecoveryEvent());
        Assert.Equal([recovery], await setup.Security.GetRecoveriesAsync(phone, default));

        // Asking again changes nothing: the clock is not restarted.
        setup.Clock.Now += TimeSpan.FromDays(3);
        Assert.Equal(recovery, await setup.RequestRecoveryAsync(laptop));

        Assert.Equal("recovery_pending", await RefusalAsync(() => setup.SignInAsync(laptop)));
        setup.Clock.Now = recovery.EligibleAtUtc;
        await setup.SignInAsync(laptop);

        // In, and no longer waiting; signing in again needs nothing.
        Assert.Empty(await setup.Security.GetRecoveriesAsync(phone, default));
        Assert.Empty(setup.LastRecoveryEvent()!);
        await setup.SignInAsync(laptop, withCertificate: false);
    }

    [Fact]
    public async Task A_finished_wait_lets_in_only_the_device_that_waited()
    {
        var (setup, person, _) = await WithAuthenticatorAsync();
        var laptop = person.NewDevice();
        await setup.RequestRecoveryAsync(laptop);
        setup.Clock.Now += TimeSpan.FromDays(8);

        Assert.Equal("authenticator_required", await RefusalAsync(() => setup.SignInAsync(person.NewDevice())));
        await setup.SignInAsync(laptop);
    }

    [Fact]
    public async Task Any_device_of_the_account_cancels_the_wait_for_good()
    {
        var (setup, person, phone) = await WithAuthenticatorAsync();
        var thief = person.NewDevice();
        await setup.RequestRecoveryAsync(thief);

        // An unbound session cannot cancel; a device can.
        Assert.Equal("device_required",
            await RefusalAsync(() => setup.Security.CancelRecoveriesAsync(Sessions.For(person.UserId), default)));
        Assert.Equal(1, await setup.Security.CancelRecoveriesAsync(phone, default));
        Assert.Empty(setup.LastRecoveryEvent()!);
        Assert.Empty(await setup.Security.GetRecoveriesAsync(phone, default));

        setup.Clock.Now += TimeSpan.FromDays(30);
        Assert.Equal("recovery_cancelled", await RefusalAsync(() => setup.SignInAsync(thief)));
        Assert.Equal("recovery_cancelled", await RefusalAsync(() => setup.RequestRecoveryAsync(thief)));

        // The right code still works for it, as for any device.
        Assert.Equal(0, await setup.Security.CancelRecoveriesAsync(phone, default));
        await setup.SignInAsync(thief, code: CodeAt(setup));
    }

    [Fact]
    public async Task A_code_ends_the_wait_too()
    {
        var (setup, person, phone) = await WithAuthenticatorAsync();
        var laptop = person.NewDevice();
        await setup.RequestRecoveryAsync(laptop);

        await setup.SignInAsync(laptop, code: CodeAt(setup));
        Assert.Empty(await setup.Security.GetRecoveriesAsync(phone, default));
    }

    [Fact]
    public async Task Only_the_identitys_holder_may_start_a_wait_and_only_where_one_is_needed()
    {
        var (setup, person, _) = await WithAuthenticatorAsync();

        var impostor = new TestIdentity(person.UserId).NewDevice();
        Assert.Equal("identity_mismatch", await RefusalAsync(() => setup.RequestRecoveryAsync(impostor)));
        Assert.Equal("invalid_credentials",
            await RefusalAsync(() => setup.RequestRecoveryAsync(new TestIdentity().NewDevice())));

        // A device already on the account just signs in.
        var laptop = person.NewDevice();
        await setup.SignInAsync(laptop, code: CodeAt(setup));
        Assert.Equal("recovery_not_needed", await RefusalAsync(() => setup.RequestRecoveryAsync(laptop)));

        // So does any device of an account with no authenticator.
        var plain = await CreateAsync();
        var other = new TestIdentity();
        await plain.SignInAsync(other.NewDevice(), Name());
        Assert.Equal("recovery_not_needed", await RefusalAsync(() => plain.RequestRecoveryAsync(other.NewDevice())));
        Assert.DoesNotContain(setup.Events.Published, e => e.Type == E2eeEventTypes.RecoveryChanged);
    }

    [Fact]
    public async Task Waits_are_bounded_and_can_be_switched_off()
    {
        var (setup, person, _) = await WithAuthenticatorAsync();
        for (var i = 0; i < 5; i++)
            await setup.RequestRecoveryAsync(person.NewDevice());
        Assert.Equal("too_many_recoveries", await RefusalAsync(() => setup.RequestRecoveryAsync(person.NewDevice())));

        var (off, owner, _) = await WithAuthenticatorAsync(TimeSpan.Zero);
        Assert.Equal("recovery_unavailable", await RefusalAsync(() => off.RequestRecoveryAsync(owner.NewDevice())));
    }

    [Fact]
    public async Task Resetting_an_identity_ends_every_wait()
    {
        var (setup, person, _) = await WithAuthenticatorAsync();
        await setup.RequestRecoveryAsync(person.NewDevice());

        await setup.Devices.EraseAsync(person.UserId, default);

        // Read as any bound session of the account would.
        Assert.Empty(await setup.Security.GetRecoveriesAsync(Sessions.For(person.UserId, Guid.NewGuid()), default));
    }

    // ── Reclaiming an account with the owner's claim code ───────────────────

    [Fact]
    public async Task A_claim_code_lets_a_new_identity_take_the_account_over()
    {
        var (setup, person, phone) = await WithAuthenticatorAsync();
        await setup.Security.PutVaultAsync(phone, new PutIdentityVaultRequest(LookupId, [1], [2]), default);
        var username = (await setup.Users.FindByIdAsync(person.UserId, default))!.Username!;

        var claim = await setup.Claims.IssueAsync(username.ToUpperInvariant(), default);
        Assert.Equal(person.UserId, claim.UserId);
        Assert.StartsWith($"RDC1-{person.UserId:D}-", claim.Code);

        // Everything is lost: a brand-new identity, certifying for the same account id.
        var reborn = new TestIdentity(person.UserId).NewDevice();
        Assert.Equal("identity_mismatch", await RefusalAsync(() => setup.SignInAsync(reborn)));
        var session = setup.Live(await setup.SignInAsync(reborn, claim: claim.Code));

        // Same account, now this identity's; the old one's devices and sessions, vault and
        // authenticator are gone, and every member is told.
        Assert.Equal(person.UserId, session.UserId);
        Assert.Equal(reborn.DeviceId, session.DeviceId);
        Assert.Equal(username, (await setup.Users.FindByIdAsync(person.UserId, default))!.Username);
        Assert.False(setup.Sessions.TryValidate(phone.Token, out _));
        Assert.Contains(setup.Events.Published, e =>
            e.Type == E2eeEventTypes.IdentityReset && e.Data is IdentityResetEvent reset && reset.UserId == person.UserId);
        Assert.Equal("vault_not_found", await RefusalAsync(() => setup.Security.GetSealedRootAsync(LookupId, default)));
        Assert.False((await setup.Security.GetAuthenticatorStatusAsync(session, default)).Enabled);

        // The new identity's other devices join by its certificate, as any identity's do.
        await setup.SignInAsync(reborn.Owner.NewDevice());
    }

    [Fact]
    public async Task RegisterDevice_in_the_gap_of_a_claim_cannot_bring_the_old_identity_back()
    {
        // A thief's request that already holds its session calls RegisterDevice between the old identity's
        // deletion and the new one's registration; it must write nothing, so the claim still succeeds.
        var calls = new List<string>();
        UserSession? held = null;
        TestDevice? stolen = null;
        var setup = await CreateAsync(listener: new CallbackDeviceListener(async (_, _) =>
        {
            try
            {
                await _devicesForGap!.RegisterDeviceAsync(held!, new RegisterDeviceRequest(stolen!.Certificate), default);
                calls.Add("ok");
            }
            catch (ApiException e)
            {
                calls.Add(e.Code);
            }
        }));
        _devicesForGap = setup.Devices;
        var person = new TestIdentity();
        var name = Name();
        await setup.SignInAsync(person.NewDevice(), name);
        setup.Clock.Now += TimeSpan.FromMinutes(1);
        stolen = person.NewDevice();
        held = setup.Live(await setup.SignInAsync(stolen));
        var claim = await setup.Claims.IssueAsync(name, default);

        var reborn = new TestIdentity(person.UserId).NewDevice();
        var session = setup.Live(await setup.SignInAsync(reborn, claim: claim.Code));

        Assert.NotEmpty(calls);
        Assert.DoesNotContain("ok", calls);
        Assert.Equal(reborn.DeviceId, session.DeviceId);
        Assert.Equal("identity_mismatch", await RefusalAsync(() => setup.SignInAsync(person.NewDevice())));
        var listed = await setup.Devices.ListDevicesAsync(session, new ListDevicesRequest([person.UserId]), default);
        Assert.Equal(reborn.DeviceId, Assert.Single(Assert.Single(listed.Users).Devices).DeviceId);
    }

    private DeviceService? _devicesForGap;

    [Fact]
    public async Task A_claim_code_works_once_for_its_account_and_lapses()
    {
        var setup = await CreateAsync();
        var alice = new TestIdentity();
        var bob = new TestIdentity();
        var aliceName = Name();
        await setup.SignInAsync(alice.NewDevice(), aliceName);
        await setup.SignInAsync(bob.NewDevice(), Name());

        var claim = await setup.Claims.IssueAsync(aliceName, default);

        // Not for another account, and not a near miss.
        Assert.Equal("invalid_claim", await RefusalAsync(() =>
            setup.SignInAsync(new TestIdentity(bob.UserId).NewDevice(), claim: claim.Code)));
        Assert.Equal("invalid_claim", await RefusalAsync(() =>
            setup.SignInAsync(new TestIdentity(alice.UserId).NewDevice(), claim: claim.Code[..^1] + (claim.Code[^1] == '0' ? '1' : '0'))));
        Assert.Equal("invalid_claim", await RefusalAsync(() =>
            setup.SignInAsync(new TestIdentity(alice.UserId).NewDevice(), claim: "nonsense")));

        // Once.
        await setup.SignInAsync(new TestIdentity(alice.UserId).NewDevice(), claim: claim.Code);
        Assert.Equal("invalid_claim", await RefusalAsync(() =>
            setup.SignInAsync(new TestIdentity(alice.UserId).NewDevice(), claim: claim.Code)));

        // A day, and a newer code replaces an older one.
        var older = await setup.Claims.IssueAsync(aliceName, default);
        var newer = await setup.Claims.IssueAsync(aliceName, default);
        Assert.Equal("invalid_claim", await RefusalAsync(() =>
            setup.SignInAsync(new TestIdentity(alice.UserId).NewDevice(), claim: older.Code)));
        setup.Clock.Now += TimeSpan.FromHours(25);
        Assert.Equal("invalid_claim", await RefusalAsync(() =>
            setup.SignInAsync(new TestIdentity(alice.UserId).NewDevice(), claim: newer.Code)));

        Assert.Equal("user_not_found", await RefusalAsync(() => setup.Claims.IssueAsync("nobody-here", default)));
    }

    [Fact]
    public async Task A_claim_code_issued_by_account_id_is_listed_until_it_is_cancelled_or_used()
    {
        var setup = await CreateAsync();
        var alice = new TestIdentity();
        var aliceName = Name();
        await setup.SignInAsync(alice.NewDevice(), aliceName);

        // By id, as the dashboard issues it when the member gives the owner their account id.
        var claim = await setup.Claims.IssueAsync(alice.UserId, default);
        Assert.Equal(aliceName, claim.Username);

        // Listed without the code, and nothing else is.
        var pending = Assert.Single(setup.Claims.ListPending());
        Assert.Equal((alice.UserId, aliceName, claim.ExpiresAtUtc), (pending.UserId, pending.Username, pending.ExpiresAtUtc));
        Assert.True(setup.Claims.HasPending(alice.UserId));

        // Cancelled: it no longer works, and the list is empty.
        Assert.True(setup.Claims.Cancel(alice.UserId));
        Assert.False(setup.Claims.Cancel(alice.UserId));
        Assert.Empty(setup.Claims.ListPending());
        Assert.Equal("invalid_claim", await RefusalAsync(() =>
            setup.SignInAsync(new TestIdentity(alice.UserId).NewDevice(), claim: claim.Code)));

        // Issued again and used: it leaves the list.
        var again = await setup.Claims.IssueAsync(alice.UserId, default);
        await setup.SignInAsync(new TestIdentity(alice.UserId).NewDevice(), claim: again.Code);
        Assert.Empty(setup.Claims.ListPending());

        // A lapsed code drops off the list by itself.
        await setup.Claims.IssueAsync(alice.UserId, default);
        setup.Clock.Now += TimeSpan.FromHours(25);
        Assert.Empty(setup.Claims.ListPending());
        Assert.False(setup.Claims.HasPending(alice.UserId));

        Assert.Equal("user_not_found", await RefusalAsync(() => setup.Claims.IssueAsync(Guid.NewGuid(), default)));
    }

    [Fact]
    public void A_claim_code_is_read_forgivingly_and_strictly()
    {
        var id = Guid.NewGuid();
        Assert.True(AccountClaimService.TryParse($"  RDC1-{id:D}-0123456789ABCDEF0123456789abcdef ", out var read, out _));
        Assert.Equal(id, read);
        Assert.False(AccountClaimService.TryParse($"RDC1-{id:D}-0123456789abcdef", out _, out _));
        Assert.False(AccountClaimService.TryParse($"RDC2-{id:D}-0123456789abcdef0123456789abcdef", out _, out _));
        Assert.False(AccountClaimService.TryParse($"RDC1-{id:D}-0123456789abcdef0123456789abcdeg", out _, out _));
        Assert.False(AccountClaimService.TryParse(null, out _, out _));
    }

    // ── The vault ────────────────────────────────────────────────────────────

    private const string LookupId = "0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task The_vault_is_the_owners_and_the_sealed_root_is_found_by_its_lookup_id()
    {
        var setup = await CreateAsync();
        var phone = setup.Live(await setup.SignInAsync(new TestIdentity().NewDevice(), Name()));
        var stranger = setup.Live(await setup.SignInAsync(new TestIdentity().NewDevice(), Name()));

        await setup.Security.PutVaultAsync(phone, new PutIdentityVaultRequest(LookupId, [1, 2, 3], [4, 5]), default);

        var mine = await setup.Security.GetVaultAsync(phone, default);
        Assert.Equal([4, 5], mine.Vault);
        Assert.Null((await setup.Security.GetVaultAsync(stranger, default)).Vault);

        var found = await setup.Security.GetSealedRootAsync(LookupId, default);
        Assert.Equal([1, 2, 3], found.SealedRoot);
        Assert.Equal([4, 5], found.Vault);
        Assert.Equal("vault_not_found",
            await RefusalAsync(() => setup.Security.GetSealedRootAsync("ffffffffffffffffffffffffffffffff", default)));
        Assert.Equal("vault_not_found", await RefusalAsync(() => setup.Security.GetSealedRootAsync("not-hex", default)));

        // Nobody can park their own blob on somebody else's lookup id, or write without a device.
        Assert.Equal("invalid_vault", await RefusalAsync(() =>
            setup.Security.PutVaultAsync(stranger, new PutIdentityVaultRequest(LookupId, [9], [9]), default)));
        Assert.Equal([1, 2, 3], (await setup.Security.GetSealedRootAsync(LookupId, default)).SealedRoot);
        Assert.Equal("device_required", await RefusalAsync(() => setup.Security.PutVaultAsync(
            Sessions.For(phone.UserId), new PutIdentityVaultRequest(LookupId, [9], [9]), default)));

        // New recovery words move it.
        await setup.Security.PutVaultAsync(
            phone, new PutIdentityVaultRequest("ffffffffffffffffffffffffffffffff", [7], [8]), default);
        Assert.Equal("vault_not_found", await RefusalAsync(() => setup.Security.GetSealedRootAsync(LookupId, default)));
    }

    [Fact]
    public async Task Resetting_an_identity_takes_its_vault_and_authenticator_with_it()
    {
        var (setup, person, phone) = await WithAuthenticatorAsync();
        await setup.Security.PutVaultAsync(phone, new PutIdentityVaultRequest(LookupId, [1], [2]), default);

        await setup.Devices.EraseAsync(person.UserId, default);

        Assert.Equal("vault_not_found", await RefusalAsync(() => setup.Security.GetSealedRootAsync(LookupId, default)));
        Assert.False((await setup.Security.GetAuthenticatorStatusAsync(Sessions.For(person.UserId), default)).Enabled);
    }

    // ── Pairing ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_device_with_no_account_is_paired_through_the_relay()
    {
        var setup = await CreateAsync();
        var phone = setup.Live(await setup.SignInAsync(new TestIdentity().NewDevice(), Name()));

        var started = setup.Security.StartPairing([1, 2, 3]);
        Assert.Null(setup.Security.TakePairingApproval(started.PairingId, started.TakeToken));

        // The id is typed by hand, so case and spaces are forgiven.
        var typed = $" {started.PairingId.ToLowerInvariant()} ";
        Assert.Equal([1, 2, 3], await setup.Security.GetPairingOfferAsync(phone, typed, default));
        Assert.Equal("device_required", await RefusalAsync(() =>
            setup.Security.GetPairingOfferAsync(Sessions.For(phone.UserId), typed, default)));

        await setup.Security.ApprovePairingAsync(phone, typed, [9, 9], default);
        Assert.Equal("pairing_not_found", await RefusalAsync(() =>
            setup.Security.ApprovePairingAsync(phone, typed, [8], default)));

        Assert.Null(setup.Security.TakePairingApproval(started.PairingId, "wrong"));
        Assert.Equal([9, 9], setup.Security.TakePairingApproval(started.PairingId, started.TakeToken));
        Assert.Null(setup.Security.TakePairingApproval(started.PairingId, started.TakeToken));
    }

    [Fact]
    public async Task A_pairing_lapses_and_open_pairings_are_bounded()
    {
        var setup = await CreateAsync();
        var started = setup.Security.StartPairing([1]);
        setup.Clock.Now += TimeSpan.FromMinutes(6);
        Assert.Null(setup.Security.TakePairingApproval(started.PairingId, started.TakeToken));

        var relay = new InMemoryPairingRelay(new E2eeOptions { MaximumOpenPairings = 2 });
        Assert.NotNull(relay.Start([1]));
        Assert.NotNull(relay.Start([1]));
        Assert.Null(relay.Start([1]));
    }

    [Fact]
    public void The_throttle_counts_per_caller_and_forgets_after_a_minute()
    {
        var clock = new AuthClock();
        var throttle = new RequestThrottle(new E2eeOptions { AnonymousRequestsPerMinute = 3 }, clock);

        for (var call = 0; call < 3; call++)
            throttle.Check("10.0.0.1");
        Assert.Equal("rate_limited", Assert.Throws<ApiException>(() => throttle.Check("10.0.0.1")).Code);
        throttle.Check("10.0.0.2");

        clock.Now += TimeSpan.FromSeconds(61);
        throttle.Check("10.0.0.1");
    }
}

/// <summary>The vault and authenticator stores, on every database the suite is pointed at.</summary>
public class AccountSecurityStoreTests
{
    private static string Lookup() => Guid.NewGuid().ToString("N");

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task A_vault_is_replaced_in_place_and_its_lookup_id_belongs_to_one_user(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var vaults = driver.CreateIdentityVaultStore(options);
        var (alice, bob) = (Guid.NewGuid(), Guid.NewGuid());
        var lookup = Lookup();

        Assert.True(await vaults.PutAsync(new IdentityVaultRecord(alice, lookup, [1], [2], DateTime.UtcNow), default));
        Assert.True(await vaults.PutAsync(new IdentityVaultRecord(alice, lookup, [1], [3, 3], DateTime.UtcNow), default));
        Assert.Equal([3, 3], (await vaults.FindAsync(alice, default))!.Vault);
        Assert.Equal(alice, (await vaults.FindByLookupAsync(lookup, default))!.UserId);

        // Somebody else cannot take the lookup id, by insert or by update.
        Assert.False(await vaults.PutAsync(new IdentityVaultRecord(bob, lookup, [9], [9], DateTime.UtcNow), default));
        var bobs = Lookup();
        Assert.True(await vaults.PutAsync(new IdentityVaultRecord(bob, bobs, [9], [9], DateTime.UtcNow), default));
        Assert.False(await vaults.PutAsync(new IdentityVaultRecord(bob, lookup, [9], [9], DateTime.UtcNow), default));
        Assert.Equal(bobs, (await vaults.FindAsync(bob, default))!.LookupId);

        // Racing first writes for one user leave one row, not an error.
        var carol = Guid.NewGuid();
        var carols = Lookup();
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
            vaults.PutAsync(new IdentityVaultRecord(carol, carols, [(byte)i], [(byte)i], DateTime.UtcNow), default))));
        Assert.All(results, Assert.True);
        Assert.NotNull(await vaults.FindAsync(carol, default));

        await vaults.DeleteAsync(alice, default);
        Assert.Null(await vaults.FindByLookupAsync(lookup, default));
    }

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task An_authenticator_step_and_a_backup_code_are_each_spent_exactly_once(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var authenticators = driver.CreateAuthenticatorStore(options);
        var user = Guid.NewGuid();
        string[] codes = ["AAAA", "BBBB", "CCCC"];

        await authenticators.PutAsync(new AuthenticatorRecord(user, [1, 2, 3], codes, 100, DateTime.UtcNow), default);
        var stored = (await authenticators.FindAsync(user, default))!;
        Assert.Equal([1, 2, 3], stored.Secret);
        Assert.Equal(codes, stored.BackupCodeHashes);
        Assert.Equal(100, stored.LastUsedStep);

        // Sixteen requests present the same code at once: one is let through.
        var steps = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => authenticators.TryAdvanceStepAsync(user, 101, default))));
        Assert.Equal(1, steps.Count(accepted => accepted));
        Assert.False(await authenticators.TryAdvanceStepAsync(user, 100, default));

        // And the same backup code.
        string[] remaining = ["AAAA", "CCCC"];
        var spent = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => authenticators.TryReplaceBackupCodesAsync(user, codes, remaining, default))));
        Assert.Equal(1, spent.Count(accepted => accepted));
        Assert.Equal(remaining, (await authenticators.FindAsync(user, default))!.BackupCodeHashes);

        // Replacing the authenticator starts over.
        await authenticators.PutAsync(new AuthenticatorRecord(user, [7], [], 5, DateTime.UtcNow), default);
        Assert.Empty((await authenticators.FindAsync(user, default))!.BackupCodeHashes);
        await authenticators.DeleteAsync(user, default);
        Assert.Null(await authenticators.FindAsync(user, default));
    }

    [Theory]
    [MemberData(nameof(TestDatabases.Providers), MemberType = typeof(TestDatabases))]
    public async Task A_device_waits_once_and_cancelling_stops_every_wait(string provider)
    {
        var (driver, options) = await TestDatabases.OpenAsync(provider);
        var recoveries = driver.CreateRecoveryStore(options);
        var user = Guid.NewGuid();
        var (laptop, tablet) = (Guid.NewGuid(), Guid.NewGuid());
        var now = new DateTime(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);

        var first = new PendingRecoveryRecord(user, laptop, [1, 2], now, now.AddDays(7), null);
        var added = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => recoveries.TryAddAsync(first, default))));
        Assert.Equal(1, added.Count(ok => ok));
        Assert.True(await recoveries.TryAddAsync(first with { DeviceId = tablet, RequestedAtUtc = now.AddHours(1) }, default));

        var listed = await recoveries.ListAsync(user, default);
        Assert.Equal([laptop, tablet], listed.Select(r => r.DeviceId));
        Assert.Equal([1, 2], listed[0].SignatureKey);
        Assert.Equal(now.AddDays(7), listed[0].EligibleAtUtc);
        Assert.Null(listed[0].CancelledAtUtc);

        Assert.Equal(2, await recoveries.CancelAllAsync(user, now.AddDays(1), default));
        Assert.Equal(0, await recoveries.CancelAllAsync(user, now.AddDays(2), default));
        Assert.Equal(now.AddDays(1), (await recoveries.FindAsync(user, laptop, default))!.CancelledAtUtc);

        Assert.True(await recoveries.DeleteAsync(user, laptop, default));
        Assert.False(await recoveries.DeleteAsync(user, laptop, default));
        await recoveries.DeleteAllAsync(user, default);
        Assert.Empty(await recoveries.ListAsync(user, default));
    }
}
