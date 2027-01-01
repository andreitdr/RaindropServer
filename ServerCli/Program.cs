using System.Data.Common;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Net.Sockets;
using RaindropServer;
using RaindropServer.Attachments;
using RaindropServer.Channels;
using RaindropServer.Channels.Text;
using RaindropServer.Channels.Voice;
using RaindropServer.Configuration;
using RaindropServer.Dashboard;
using RaindropServer.Data;
using RaindropServer.Data.Migrations;
using RaindropServer.Data.Relational;
using RaindropServer.E2ee;
using RaindropServer.Events;
using RaindropServer.Grpc;
using RaindropServer.Members;
using RaindropServer.Roles;
using RaindropServer.Security;
using RaindropServer.Users;
using RaindropServer.Voice.LiveKit;
using ServerCli;

// `ServerCli probe <url>` asks a running server for its handshake instead of running one; deploy.sh uses
// it to check that a redeployed server came back with the same identity key.
if (args is ["probe", var probeUrl])
    return await ServerProbe.RunAsync(probeUrl);

// `ServerCli check` checks this server's configuration and everything it names that can be asked —
// the media server, the attachments folder, the push gateway — then exits: 0 when the server would
// start without a problem, 1 when it would not. It starts nothing, opens no port and touches neither
// the database nor the certificate. deploy.sh runs it on a new image before replacing the running server.
var checkOnly = args is ["check"];

// ── 1. Read the server owner's configuration, and check it ───────────────────
// raindrop.json sits next to the executable; RAINDROP_* environment variables override it. Every
// section is then handed to the component whose settings they are, and everything the owner has got
// wrong is reported at once — a server that will not work is worth saying so before it listens.
var report = new ConfigurationReport();
var config = ServerConfig.Load(report);
config.Validate(report);

if (!PrintProblems(report, "raindrop.json"))
    return 1;

// `ServerCli migrate --script` prints the SQL that would bring the configured database up to this build's
// schema version, and changes nothing — for an owner whose database schema is changed by somebody else
// (database.autoCreateSchema off). With the setting on, the server applies the migrations itself at start.
if (args is ["migrate", "--script"])
    return await PrintMigrationScriptAsync(config);

// ── 2. Configure services ────────────────────────────────────────────────────
// AddRaindropServer brings in the whole domain; AddRaindropGrpc serves it — every client talks to this
// server through the raindrop.v1 gRPC services (the RaindropProto repo). AddRaindropDatabase enables one
// of the installed database modules; nothing is stored until it is.
IServiceCollection services;
try
{
    services = new ServiceCollection();

    // The media server goes in first: the voice subsystem only fills in a transport when there is
    // none yet, and the one it would fill in refuses every join.
    if (config.VoiceProvider == "livekit")
        services.AddRaindropLiveKit(config.ApplyTo);

    services.AddRaindropServer(config.ApplyTo, config.ApplyTo, config.ApplyTo,
        configureVoice: config.ApplyTo, configureAttachments: config.ApplyTo, configureE2ee: config.ApplyTo,
        configureNotifications: config.ApplyTo, configureRateLimits: config.ApplyTo);
    services.AddRaindropGrpc();

    // Which build this is and when it started — the owner's dashboard shows both; clients never see them.
    services.AddSingleton(ServerBuildInfo.For(typeof(ServerConfig).Assembly));

    if (checkOnly)
    {
        // Registered, never connected to: the checks below only need the services to be resolvable.
        services.AddRaindropDatabase(config.ApplyTo);
        var checkDashboard = new DashboardOptions();
        config.ApplyTo(checkDashboard);
        if (checkDashboard.Enabled)
            services.AddRaindropDashboard(checkDashboard);
    }
}
catch (InvalidOperationException ex)
{
    // A permission name that does not exist, or a media server named but not described, is the server
    // owner's typo to fix, not a stack trace.
    Console.Error.WriteLine($"Cannot start Raindrop: {ex.Message}");
    return 1;
}

if (checkOnly)
{
    var surroundings = await services.RunRaindropStartupChecksAsync(new ConfigurationReport());
    if (!PrintProblems(surroundings, "this server's surroundings"))
        return 1;

    Console.WriteLine("raindrop.json and the RAINDROP_* variables are valid, and everything they name answered.");
    Console.WriteLine(DescribeNotifications(config.Notifications));
    Console.WriteLine("Not checked here: the database connection and the TLS certificate, which the server checks as it starts.");
    return 0;
}

// ── 3. Enable the database and create any missing tables ─────────────────────
// Done before the server starts listening, so the first request cannot arrive without a schema.
try
{
    services.AddRaindropDatabase(config.ApplyTo);
    await services.InitializeRaindropDatabaseAsync();
}
catch (Exception ex) when (ex is InvalidOperationException or DbException)
{
    // A wrong driver name or an unreachable database is the server owner's typo to fix, not a crash
    // to hand them a stack trace for.
    Console.Error.WriteLine($"Cannot start Raindrop: {ex.Message}");
    Console.Error.WriteLine($"Check the 'database' section of raindrop.json. Installed drivers: {DatabaseDriverRegistry.DescribeAvailable()}.");
    return 1;
}

// ── 4. Load the TLS certificate, generating one on first start ───────────────
ServerHostOptions hostOptions;
try
{
    hostOptions = config.CreateHostOptions();
}
catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException
                               or InvalidOperationException)
{
    Console.Error.WriteLine($"Cannot start Raindrop: {ex.Message}");
    Console.Error.WriteLine("Check the 'urls' and 'tls' sections of raindrop.json.");
    return 1;
}

// The owner's dashboard, on a port of its own that clients never use (docs/dashboard.md).
var dashboardOptions = new DashboardOptions();
config.ApplyTo(dashboardOptions);

if (dashboardOptions.Enabled)
{
    services.AddRaindropDashboard(dashboardOptions);
    hostOptions.Listeners.Add(dashboardOptions.Listener);
}

var fingerprint = hostOptions.Certificate is { } certificate ? ServerCertificate.Fingerprint(certificate) : null;

// The long-lived key that vouches for the certificate. Signing the fingerprint on every start is what
// lets the owner swap raindrop.pfx: clients that pinned this key follow the change instead of refusing.
ServerIdentityKey identityKey;
try
{
    identityKey = config.LoadIdentityKey();
}
catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException
                               or ArgumentException)
{
    Console.Error.WriteLine($"Cannot start Raindrop: the server identity key could not be loaded: {ex.Message}");
    Console.Error.WriteLine("Check 'tls.identityKeyPath' in raindrop.json.");
    return 1;
}

services.AddSingleton(identityKey);
services.AddSingleton(new ServerIdentity(
    ServerIdentity.CurrentProtocolVersion,
    fingerprint,
    identityKey.PublicKey,
    fingerprint is null ? null : identityKey.SignTlsBinding(fingerprint))
{
    Capabilities =
    [
        .. fingerprint is null ? Array.Empty<string>() : [ServerIdentity.TlsIdentityBindingCapability],
        ServerIdentity.E2eeDevicesCapability, ServerIdentity.E2eeDeliveryCapability, ServerIdentity.E2eeGroupResetCapability,
        ServerIdentity.E2eeVoiceCapability, ServerIdentity.IdentityReplacementCapability,
        // Camera video needs a media server to carry it and a cap above zero to allow it. Left out
        // otherwise, so a client hides the camera button rather than offering one that always fails.
        .. config.Voice.Provider is not null && config.Voice.MaximumCameraPublishers > 0
            ? [ServerIdentity.VoiceVideoCapability]
            : Array.Empty<string>(),
        // The same for screen sharing, with its own cap.
        .. config.Voice.Provider is not null && config.Voice.MaximumScreenShares > 0
            ? [ServerIdentity.VoiceScreenCapability]
            : Array.Empty<string>(),
        .. config.Attachments.Enabled ? [ServerIdentity.AttachmentsCapability] : Array.Empty<string>(),
        // Only while the owner has notifications on: a client that does not see it shows no unread
        // dots and offers no mute, and never asks.
        .. config.Notifications.Enabled ? [ServerIdentity.NotificationsCapability] : Array.Empty<string>(),
        ServerIdentity.HistoryAroundCapability, ServerIdentity.MessageUpdatesCapability, ServerIdentity.TypingCapability,
        ServerIdentity.PinsCapability, ServerIdentity.ChannelLayoutCapability, ServerIdentity.ProfilesCapability,
        ServerIdentity.DisappearingMessagesCapability, ServerIdentity.ReportsCapability, ServerIdentity.ReportFilesCapability,
        .. config.Channels.AllowDirectMessages ? [ServerIdentity.DirectMessagesCapability] : Array.Empty<string>()
    ]
});
var identityFingerprint = ServerCertificate.FormatFingerprint(SHA256.HashData(identityKey.PublicKey));

// ── 5. Check what can only be found out by going and looking ─────────────────
// The certificate against the addresses it will be presented on, and every module's own startup
// check — for voice, that the media server is there and accepts this server's credentials. Done
// before the port opens, so an owner hears it from the console rather than from the first member
// who cannot join a call.
var startup = new ConfigurationReport();
hostOptions.Validate(startup);
await services.RunRaindropStartupChecksAsync(startup);

if (!PrintProblems(startup, "this server's surroundings"))
    return 1;

// ── 6. Start the HTTP server on a background thread ──────────────────────────
// ServerHost.Start() launches ASP.NET Core in a Task.Run so this thread is free.
await using var server = ServerHost.Start(services, hostOptions);

try
{
    // Binding happens on the background thread; without this the console would cheerfully announce
    // a server that never got hold of its port.
    await server.WaitUntilStartedAsync();
}
catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException)
{
    Console.Error.WriteLine($"Cannot start Raindrop: {ex.Message}");
    return 1;
}

Console.WriteLine($"Raindrop server is running on {string.Join(", ", config.Urls)}");
Console.WriteLine($"Database: {config.Database.Provider}");

if (fingerprint is null)
    Console.WriteLine("TLS: the certificate's fingerprint could not be read; clients will not be able to pin it.");
else
{
    Console.WriteLine($"TLS fingerprint (SHA-256): {fingerprint}");

    if (hostOptions.SslProtocols.HasFlag(SslProtocols.Tls12))
        Console.WriteLine(ServerHostOptions.PlatformServesTls13
            ? "TLS: 1.2 and 1.3 (tls.allowTls12 is on)."
            : "TLS: 1.2 and 1.3 — this platform cannot serve TLS 1.3 alone; run in Docker or on Linux for 1.3-only.");
}

Console.WriteLine($"Server identity (SHA-256): {identityFingerprint}");

Console.WriteLine(config.VoiceProvider is null
    ? "Voice: off — set voice.provider in raindrop.json to let members join calls."
    : $"Voice: {config.VoiceProvider} at {config.Voice.LiveKit?.ApiUrl}");

Console.WriteLine(config.Attachments.Enabled
    ? $"Attachments: up to {config.Attachments.MaximumFileSizeMegabytes} MB, kept in {server.Services.GetRequiredService<AttachmentOptions>().StoragePath}"
    : "Attachments: off — set attachments.enabled in raindrop.json to let members share files.");

Console.WriteLine(DescribeNotifications(config.Notifications));

var dashboard = dashboardOptions.Enabled ? server.Services.GetRequiredService<DashboardAuth>() : null;
PrintDashboard();

Console.WriteLine("Type 'help' for commands, 'quit' to stop.\n");

// Granting a role from the terminal has to go through the very service that is answering requests,
// or it would be writing behind the running server's back — and its permission cache would not know.
var roles = server.Services.GetRequiredService<RoleService>();
var events = server.Services.GetRequiredService<IEventConnectionRegistry>();
var voiceState = server.Services.GetRequiredService<IVoiceStateStore>();
var channelStore = server.Services.GetRequiredService<IChannelStore>();
var userStore = server.Services.GetRequiredService<IUserStore>();
var claims = server.Services.GetRequiredService<AccountClaimService>();
var moderation = server.Services.GetRequiredService<ModerationService>();

// ── 7. The server owner's console ────────────────────────────────────────────
// The server runs independently; use this loop for your own CLI commands.

// Completes when the server begins to stop. Ctrl-C and SIGTERM arrive this way: the host handles both
// signals itself and stops serving, so the console only has to notice and let the process end.
// RunContinuationsAsynchronously matters here: without it, the whole shutdown would run inline on the
// runtime's signal-handling thread, and no further signal would be processed until it was over.
var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
using var stoppingRegistration = server.Services.GetRequiredService<IHostApplicationLifetime>()
    .ApplicationStopping.Register(() => stopping.TrySetResult());

while (true)
{
    var input = (await ReadLineAsync())?.Trim();

    if (input is null)
    {
        // The server is stopping, or there is no console to read from — a container started without a
        // TTY, say. Then there is nobody to take commands from, so keep serving until asked to stop.
        await stopping.Task;
        break;
    }

    if (input.Equals("quit", StringComparison.OrdinalIgnoreCase))
        break;

    // Split before the switch: grant and revoke take arguments, and a role name may contain spaces
    // where a username may not, so the username is one word and the role is everything after it.
    var words = input.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    switch (words.Length == 0 ? string.Empty : words[0].ToLowerInvariant())
    {
        case "":
            break;

        case "help":
            Console.WriteLine("  drivers                  list the installed database modules");
            Console.WriteLine("  db                       show which database this server is using, and its schema version");
            Console.WriteLine("  fingerprint              show the TLS and identity fingerprints clients pin");
            Console.WriteLine("  roles                    list this server's roles and what they grant");
            Console.WriteLine("  grant <user> <role>      give a member a role");
            Console.WriteLine("  revoke <user> <role>     take a role away from a member");
            Console.WriteLine("  reclaim <user>           let a member who lost everything take their account back");
            Console.WriteLine("  reclaims                 list the claim codes waiting to be used");
            Console.WriteLine("  reclaim-cancel <user>    withdraw a member's claim code");
            Console.WriteLine("  kick <user> <time>       remove a member for a while, e.g. kick alice 2h (m, h, d or w)");
            Console.WriteLine("  ban <user> [reason]      remove a member until you lift it");
            Console.WriteLine("  unban <user>             lift a member's kick or ban");
            Console.WriteLine("  bans                     list the kicks and bans in force");
            Console.WriteLine("  invite [uses] [days]     make an invite code, optionally for so many people or days");
            Console.WriteLine("  invites                  list the invites that still work");
            Console.WriteLine("  invite-revoke <id>       withdraw an invite");
            Console.WriteLine("  dashboard                show where the owner's dashboard is, and its setup code if it needs one");
            Console.WriteLine("  dashboard-reset          forget the dashboard's password and issue a new setup code");
            Console.WriteLine("  events                   show how many clients are listening for events");
            Console.WriteLine("  voice                    list who is in which voice call");
            Console.WriteLine("  purge-plaintext          delete every message stored before end-to-end encryption");
            Console.WriteLine("  reports [all]            show the latest open reported messages, or every status with 'all'");
            Console.WriteLine("  report-resolve <id> [note]  mark a report resolved");
            Console.WriteLine("  report-dismiss <id> [note]  mark a report dismissed: it needed nothing");
            Console.WriteLine("  attachments              show how many files are stored, and how much room they take");
            Console.WriteLine("  quit                     stop the server");
            break;

        case "roles":
            await PrintRolesAsync();
            break;

        case "grant":
        case "revoke":
            await ChangeRoleAsync(words);
            break;

        case "reclaim":
            await ReclaimAsync(words);
            break;

        case "reclaims":
            PrintClaims();
            break;

        case "reclaim-cancel":
            await CancelClaimAsync(words);
            break;

        case "kick" or "ban":
            await RemoveMemberAsync(words);
            break;

        case "unban":
            await UnbanAsync(words);
            break;

        case "bans":
            await PrintBansAsync();
            break;

        case "invite":
            await CreateInviteAsync(words);
            break;

        case "invites":
            await PrintInvitesAsync();
            break;

        case "invite-revoke":
            await RevokeInviteAsync(words);
            break;

        case "dashboard":
            PrintDashboard();
            break;

        case "dashboard-reset":
            await ResetDashboardAsync();
            break;

        case "events":
            Console.WriteLine($"  {events.Count} event stream(s) open");
            break;

        case "voice":
            await PrintVoiceCallsAsync();
            break;

        case "reports":
            await PrintReportsAsync(words);
            break;

        case "report-resolve" or "report-dismiss":
            await ResolveReportAsync(words);
            break;

        case "attachments":
            await PrintAttachmentsAsync();
            break;

        case "purge-plaintext":
            await PurgePlaintextAsync();
            break;

        case "fingerprint":
            Console.WriteLine(fingerprint is null
                ? "  TLS is off, so this server has no fingerprint of its own."
                : $"  TLS:      {fingerprint}");
            Console.WriteLine($"  identity: {identityFingerprint}");
            break;

        case "drivers":
            Console.WriteLine($"  installed: {DatabaseDriverRegistry.DescribeAvailable()}");
            Console.WriteLine($"  enabled:   {config.Database.Provider}");
            break;

        case "db":
            Console.WriteLine($"  provider:  {config.Database.Provider}");
            await PrintSchemaVersionAsync();
            Console.WriteLine($"  retention: {config.Users.DataRetentionDays} days after a user leaves");
            break;

        default:
            Console.WriteLine($"Unknown command '{input}'. Type 'help'.");
            break;
    }
}

Console.WriteLine("Shutting down...");
return 0;

// Prints what a configuration check found, and says whether the server may carry on. Warnings go to
// stdout and errors to stderr, so a container's logs keep the two apart.
// One line on whether this server notifies, and how phones hear about messages.
static string DescribeNotifications(NotificationConfig notifications) =>
    !notifications.Enabled
        ? "Notifications: off — set notifications.enabled in raindrop.json to keep read state and mutes and notify members."
        : string.IsNullOrWhiteSpace(notifications.PushGatewayUrl)
            ? "Notifications: on, without phone pushes — set notifications.pushGatewayUrl to push to phones whose app is closed."
            : $"Notifications: on, phone pushes through {notifications.PushGatewayUrl.Trim()}";

static bool PrintProblems(ConfigurationReport report, string subject)
{
    if (report.HasProblems)
        Console.WriteLine($"Checked {subject}:");

    foreach (var problem in report.Ordered())
    {
        var error = problem.Severity == ConfigurationSeverity.Error;
        var stream = error ? Console.Error : Console.Out;

        stream.WriteLine($"  {(error ? "error  " : "warning")} {problem.Setting}: {problem.Message}");

        if (problem.Remedy is { } remedy)
            stream.WriteLine($"          {remedy}");
    }

    if (!report.HasErrors)
        return true;

    Console.Error.WriteLine("Cannot start Raindrop until the errors above are fixed.");
    return false;
}

// Prints every role and what it grants — the console's answer to "who can do what on this server".
async Task PrintRolesAsync()
{
    foreach (var role in await roles.ListForConsoleAsync(CancellationToken.None))
    {
        var granted = PermissionNames.Of(role.Permissions);

        Console.WriteLine($"  {role.Name}  [{RoleKindNames.Of(role.Kind)}]");
        Console.WriteLine($"      {(granted.Count == 0 ? "nothing" : string.Join(", ", granted))}");
    }
}

// Lists every voice call and who is in it — read from the running server's own record of them.
async Task PrintVoiceCallsAsync()
{
    var participants = await voiceState.ListAsync(null, CancellationToken.None);

    if (participants.Count == 0)
    {
        Console.WriteLine("  nobody is in a voice call");
        return;
    }

    foreach (var call in participants.GroupBy(participant => participant.ChannelId))
    {
        var channel = await channelStore.FindByIdAsync(call.Key, CancellationToken.None);
        var cameras = call.Count(participant => participant.CameraOn);
        var cap = config.Voice.MaximumCameraPublishers;
        var shares = call.Count(participant => participant.ScreenShareOn);
        var shareCap = config.Voice.MaximumScreenShares;

        var counts = new List<string>();
        if (cap > 0) counts.Add($"{cameras}/{cap} camera(s)");
        if (shareCap > 0) counts.Add($"{shares}/{shareCap} screen share(s)");

        Console.WriteLine($"  {channel?.Name ?? call.Key.ToString()}" +
                          (counts.Count == 0 ? "" : $"  ({string.Join(", ", counts)})"));

        foreach (var participant in call)
        {
            var user = await userStore.FindByIdAsync(participant.UserId, CancellationToken.None);
            var flags = new List<string>();
            if (!participant.Connected) flags.Add("connecting");
            if (participant.SelfDeaf) flags.Add("deafened");
            else if (participant.SelfMute) flags.Add("muted");
            if (participant.ServerMute) flags.Add("muted for everyone");
            if (participant.Suppressed) flags.Add("cannot speak");
            if (participant.CameraOn) flags.Add("camera on");
            else if (participant.CameraSuppressed) flags.Add("no camera");
            if (participant.ScreenShareOn)
                flags.Add(participant.ScreenShareKind == ScreenShareKinds.Window
                    ? participant.ScreenShareAudio ? "sharing a window with sound" : "sharing a window"
                    : "sharing a screen");

            Console.WriteLine($"      {user?.Username ?? participant.UserId.ToString()}" +
                              (flags.Count == 0 ? "" : $"  ({string.Join(", ", flags)})"));
        }
    }
}

// The latest reports: encrypted messages members revealed to administrators, each proven by its author's
// device signature.
async Task PrintReportsAsync(string[] words)
{
    var all = words.Length > 1 && words[1].Equals("all", StringComparison.OrdinalIgnoreCase);
    var reportStore = server.Services.GetRequiredService<IMessageReportStore>();
    var reports = await reportStore.ListAsync(
        null, all ? [] : [ReportStatus.Open], null, 20, CancellationToken.None);
    var files = await reportStore.ListFilesAsync(reports.Select(report => report.ReportId).ToList(), CancellationToken.None);
    if (reports.Count == 0)
    {
        Console.WriteLine(all ? "  no messages have been reported" : "  no open reports ('reports all' shows the closed ones)");
        return;
    }

    foreach (var report in reports)
    {
        var channel = await channelStore.FindByIdAsync(report.ChannelId, CancellationToken.None);
        var author = await userStore.FindByIdAsync(report.AuthorId, CancellationToken.None);
        var reporter = await userStore.FindByIdAsync(report.ReporterId, CancellationToken.None);
        var place = channel is null ? "a deleted channel" : channel.IsDirect ? "a direct message" : $"#{channel.Name}";
        Console.WriteLine($"  {report.ReportedAtUtc:u}  [{ReportStatusNames.Of(report.Status)}]  {place}  " +
                          $"{author?.Username ?? report.AuthorId.ToString()} (reported by {reporter?.Username ?? report.ReporterId.ToString()})");
        Console.WriteLine($"      \"{report.Body}\"" + (report.Reason is null ? "" : $"  — {report.Reason}"));

        if (files.TryGetValue(report.ReportId, out var carried))
            Console.WriteLine("      files: " + string.Join(", ", carried
                .Where(file => file.Kind == AttachmentNames.FileKind)
                .Select(file => file.Extension.Length == 0 ? "no type" : $".{file.Extension}")) +
                (carried.Any(file => file.Key is not null) ? "  (administrators can open them in the app)" : ""));

        if (report.Status != ReportStatus.Open)
        {
            var closer = report.ResolvedBy is { } by
                ? (await userStore.FindByIdAsync(by, CancellationToken.None))?.Username ?? by.ToString()
                : "the console";
            Console.WriteLine($"      {ReportStatusNames.Of(report.Status)} by {closer} at {report.ResolvedAtUtc:u}" +
                              (report.ResolutionNote is null ? "" : $": {report.ResolutionNote}"));
        }

        Console.WriteLine($"      id {report.ReportId}");
    }
}

// Closes a report from the console. Nothing is destroyed, so no 'yes' is asked for; administrators' screens
// follow through the same event an administrator's own change sends.
async Task ResolveReportAsync(string[] words)
{
    var dismiss = words[0].Equals("report-dismiss", StringComparison.OrdinalIgnoreCase);
    if (words.Length < 2 || !Guid.TryParse(words[1], out var reportId))
    {
        Console.WriteLine($"  Usage: {words[0].ToLowerInvariant()} <id> [note] (the id 'reports' lists)");
        return;
    }

    try
    {
        var note = words.Length > 2 ? string.Join(' ', words[2..]) : null;
        var report = await server.Services.GetRequiredService<MessageReportService>().ResolveFromConsoleAsync(
            new ResolveReportRequest(reportId, dismiss ? ReportStatus.Dismissed : ReportStatus.Resolved, note),
            CancellationToken.None);
        Console.WriteLine($"  The report is {ReportStatusNames.Of(report.Status)}.");
    }
    catch (Exception ex) when (ex is ApiException or DbException)
    {
        Console.WriteLine($"  {ex.Message}");
    }
}

// How many encrypted files this server holds and how much room they take — the one thing about them the
// owner can know, since their names and contents are end-to-end encrypted.
async Task PrintAttachmentsAsync()
{
    var options = server.Services.GetRequiredService<AttachmentOptions>();
    var stats = await server.Services.GetRequiredService<IAttachmentStore>().GetStatisticsAsync(CancellationToken.None);

    Console.WriteLine(options.Enabled ? $"  folder:   {options.StoragePath}" : "  attachments are off");
    Console.WriteLine($"  sent:     {stats.Attached} file(s), {AttachmentOptions.Describe(stats.AttachedBytes)}");
    Console.WriteLine($"  pending:  {stats.Pending} upload(s) not yet sent, {AttachmentOptions.Describe(stats.PendingBytes)}");

    if (stats.AwaitingRemoval > 0)
        Console.WriteLine($"  removing: {stats.AwaitingRemoval} file(s) from deleted messages, on the next maintenance pass");
}

// The last resort for a member who lost every device, their recovery words and any backup: a
// one-time code their new identity redeems to take the account over (AccountClaimService). Nothing
// changes until it is redeemed; then their old identity is reset, visibly, as a reset by them would be.
async Task ReclaimAsync(string[] words)
{
    if (words.Length != 2)
    {
        Console.WriteLine("  Usage: reclaim <user>");
        return;
    }

    Console.WriteLine($"  Only do this once you are sure the person asking is '{words[1]}' — in person, or by a");
    Console.WriteLine("  channel you trust. Whoever redeems the code becomes that member: their devices are signed");
    Console.WriteLine("  out, every member sees their safety number change, and messages they could read before");
    Console.Write("  stay unreadable to the new identity. Type 'yes' to issue a code: ");
    if (!string.Equals((await ReadLineAsync())?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine("  No code was issued.");
        return;
    }

    try
    {
        var claim = await claims.IssueAsync(words[1], CancellationToken.None);
        Console.WriteLine($"  Claim code for {claim.Username}, good once until {claim.ExpiresAtUtc:yyyy-MM-dd HH:mm} UTC:");
        Console.WriteLine();
        Console.WriteLine($"    {claim.Code}");
        Console.WriteLine();
        Console.WriteLine("  They enter it in Raindrop when joining this server, from a new identity. Issuing another");
        Console.WriteLine("  replaces this one; restarting the server forgets it.");
    }
    catch (ApiException ex)
    {
        Console.WriteLine($"  {ex.Message}");
    }
}

// Deletes every plaintext message and the archive of deleted messages' text: everything the server
// could read. Encrypted messages stay. Asks first, since it cannot be undone.
async Task PurgePlaintextAsync()
{
    Console.Write("  Delete every plaintext message and the deleted-message archive? This cannot be undone. Type 'yes': ");
    if (!string.Equals((await ReadLineAsync())?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine("  Nothing was deleted.");
        return;
    }

    try
    {
        var messages = await server.Services.GetRequiredService<ITextMessageStore>().PurgePlaintextAsync(CancellationToken.None);
        var archived = await server.Services.GetRequiredService<IDeletedMessageStore>().PurgeAsync(CancellationToken.None);
        Console.WriteLine($"  Deleted {messages} plaintext message(s) and {archived} archived message(s).");
    }
    catch (Exception ex) when (ex is DbException or NotSupportedException)
    {
        Console.WriteLine($"  {ex.Message}");
    }
}

// The claim codes issued and not yet used — from here or from the dashboard — without the codes themselves.
void PrintClaims()
{
    var pending = claims.ListPending();
    if (pending.Count == 0)
    {
        Console.WriteLine("  no claim codes are waiting to be used");
        return;
    }

    foreach (var claim in pending)
        Console.WriteLine($"  {claim.Username}  issued {claim.IssuedAtUtc:yyyy-MM-dd HH:mm} UTC, works until {claim.ExpiresAtUtc:yyyy-MM-dd HH:mm} UTC");
}

// Withdraws a member's claim code — one given to the wrong person, or no longer needed.
async Task CancelClaimAsync(string[] words)
{
    if (words.Length != 2)
    {
        Console.WriteLine("  Usage: reclaim-cancel <user>");
        return;
    }

    var user = await userStore.FindByUsernameAsync(words[1].Trim().ToLowerInvariant(), CancellationToken.None);
    Console.WriteLine(user is not null && claims.Cancel(user.UserId)
        ? $"  The claim code for {user.Username} no longer works."
        : $"  '{words[1]}' has no claim code waiting.");
}

// Where the dashboard listens, and — until somebody has set it up — the code its first visit needs.
void PrintDashboard()
{
    if (dashboard is null)
    {
        Console.WriteLine("Dashboard: off — set dashboard.enabled in raindrop.json to see this server from a browser.");
        return;
    }

    Console.WriteLine($"Dashboard: {dashboardOptions.Url} (from {string.Join(", ", dashboardOptions.AllowedNetworks)})");

    if (dashboard.PendingSetupCode is { } code)
        Console.WriteLine($"Dashboard setup code: {code}  — open the dashboard and enter it to choose its username and password.");
}

// The way back in for an owner who forgot the dashboard's password: whoever is at the console owns the
// server, so they may start the dashboard's setup again.
async Task ResetDashboardAsync()
{
    if (dashboard is null)
    {
        Console.WriteLine("  The dashboard is off.");
        return;
    }

    Console.Write("  Forget the dashboard's username and password and sign out every browser? Type 'yes': ");
    if (!string.Equals((await ReadLineAsync())?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine("  Nothing was changed.");
        return;
    }

    try
    {
        var code = dashboard.Reset();
        Console.WriteLine($"  New setup code: {code}  — open {dashboardOptions.Url} and enter it to set the dashboard up again.");
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        Console.WriteLine($"  The account file could not be deleted: {ex.Message}");
    }
}

// Grants or revokes a role from the terminal. These bypass every permission check by design: whoever
// is at the console owns the machine, the database and the process, so there is nothing left for a
// check to protect. It is the recovery path for a server whose owner left, and the only way to grant
// the first role on a server with firstMemberBecomesOwner turned off.
async Task ChangeRoleAsync(string[] words)
{
    if (words.Length < 3)
    {
        Console.WriteLine($"  usage: {words[0]} <username> <role name>");
        return;
    }

    var username = words[1];
    var roleName = string.Join(' ', words[2..]);

    try
    {
        Console.WriteLine("  " + (words[0].Equals("grant", StringComparison.OrdinalIgnoreCase)
            ? await roles.GrantFromConsoleAsync(username, roleName, CancellationToken.None)
            : await roles.RevokeFromConsoleAsync(username, roleName, CancellationToken.None)));
    }
    catch (Exception ex) when (ex is InvalidOperationException or DbException)
    {
        Console.WriteLine($"  {ex.Message}");
    }
}

// The next line typed at the console, or null when none will come: the input has ended, or the server is
// stopping. Nothing can cancel Console.ReadLine, so it waits on a thread of its own, which a stopping
// server leaves behind; being a background thread, it does not keep the process alive.
async Task<string?> ReadLineAsync()
{
    if (stopping.Task.IsCompleted)
        return null;

    var line = Task.Factory.StartNew(
        Console.ReadLine, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    if (await Task.WhenAny(line, stopping.Task) == line)
        return await line;

    Console.WriteLine(); // Ends the line the cursor was left on: a question, or a command half typed.
    return null;
}

// Kicks (for a while) or bans (until lifted) a member, after a 'yes': their sessions end at once.
async Task RemoveMemberAsync(string[] words)
{
    var kick = words[0].Equals("kick", StringComparison.OrdinalIgnoreCase);
    if (words.Length < 2 || (kick && words.Length != 3))
    {
        Console.WriteLine(kick ? "  Usage: kick <user> <time>, e.g. kick alice 2h (m, h, d or w)" : "  Usage: ban <user> [reason]");
        return;
    }

    DateTime? until = null;
    if (kick)
    {
        if (ParseDuration(words[2]) is not { } length)
        {
            Console.WriteLine($"  '{words[2]}' is not a length of time; try 30m, 2h, 3d or 1w.");
            return;
        }

        until = DateTime.UtcNow + length;
    }

    var user = await userStore.FindByUsernameAsync(words[1].Trim().ToLowerInvariant(), CancellationToken.None);
    if (user is null)
    {
        Console.WriteLine($"  There is no member called '{words[1]}'.");
        return;
    }

    Console.Write(kick
        ? $"  Remove {user.Username} until {until:yyyy-MM-dd HH:mm} UTC? Type 'yes': "
        : $"  Ban {user.Username} until you lift it? Type 'yes': ");
    if (!string.Equals((await ReadLineAsync())?.Trim(), "yes", StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine("  Nothing was changed.");
        return;
    }

    try
    {
        var reason = kick || words.Length < 3 ? null : string.Join(' ', words[2..]);
        await moderation.RemoveFromConsoleAsync(
            user.UserId, kick ? RemovalKind.Kick : RemovalKind.Ban, until, reason, CancellationToken.None);
        Console.WriteLine(kick ? $"  {user.Username} is removed until {until:yyyy-MM-dd HH:mm} UTC." : $"  {user.Username} is banned.");
    }
    catch (Exception ex) when (ex is ApiException or DbException)
    {
        Console.WriteLine($"  {ex.Message}");
    }
}

async Task UnbanAsync(string[] words)
{
    if (words.Length != 2)
    {
        Console.WriteLine("  Usage: unban <user>");
        return;
    }

    var user = await userStore.FindByUsernameAsync(words[1].Trim().ToLowerInvariant(), CancellationToken.None);
    Console.WriteLine(user is not null && await moderation.UnbanFromConsoleAsync(user.UserId, CancellationToken.None)
        ? $"  {user.Username} may come back."
        : $"  '{words[1]}' is not kicked or banned.");
}

async Task PrintBansAsync()
{
    var bans = await moderation.ListBansFromConsoleAsync(CancellationToken.None);
    if (bans.Count == 0)
    {
        Console.WriteLine("  nobody is kicked or banned");
        return;
    }

    foreach (var (ban, username) in bans)
    {
        var name = username ?? ban.UserId.ToString();
        var lasts = ban.UntilUtc is { } until ? $"kicked until {until:yyyy-MM-dd HH:mm} UTC" : "banned";
        Console.WriteLine($"  {name}  {lasts}{(ban.Reason is { } reason ? $"  ({reason})" : "")}");
    }
}

async Task CreateInviteAsync(string[] words)
{
    int? uses = null;
    DateTime? expires = null;

    if (words.Length > 1)
    {
        if (!int.TryParse(words[1], out var parsedUses) || parsedUses < 1)
        {
            Console.WriteLine("  Usage: invite [uses] [days] — uses at least 1, days more than 0");
            return;
        }

        uses = parsedUses;
    }

    if (words.Length > 2)
    {
        if (!double.TryParse(words[2], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var days) || days <= 0)
        {
            Console.WriteLine("  Usage: invite [uses] [days] — uses at least 1, days more than 0");
            return;
        }

        expires = DateTime.UtcNow.AddDays(days);
    }

    var created = await moderation.CreateInviteFromConsoleAsync(uses, expires, CancellationToken.None);
    Console.WriteLine($"  code: {created.Code}");
    Console.WriteLine("  Give it to the person joining; it is not shown again. " +
                      $"{(uses is null ? "Any number of people" : $"{uses} person(s)")} may join with it" +
                      $"{(expires is null ? "" : $", until {expires:yyyy-MM-dd HH:mm} UTC")}.");
}

async Task PrintInvitesAsync()
{
    var invites = await moderation.ListInvitesFromConsoleAsync(CancellationToken.None);
    if (invites.Count == 0)
    {
        Console.WriteLine("  no invites work right now");
        return;
    }

    foreach (var invite in invites)
    {
        var uses = invite.MaxUses is { } max ? $"{invite.Uses}/{max} used" : $"{invite.Uses} used";
        var expires = invite.ExpiresAtUtc is { } at ? $", until {at:yyyy-MM-dd HH:mm} UTC" : "";
        Console.WriteLine($"  {invite.InviteId}  {uses}{expires}");
    }
}

async Task RevokeInviteAsync(string[] words)
{
    if (words.Length != 2 || !Guid.TryParse(words[1], out var inviteId))
    {
        Console.WriteLine("  Usage: invite-revoke <id> (the id 'invites' lists)");
        return;
    }

    Console.WriteLine(await moderation.RevokeInviteFromConsoleAsync(inviteId, CancellationToken.None)
        ? "  The invite no longer works."
        : "  No invite that still works has that id.");
}

// "30m", "2h", "3d", "1w" — the lengths a kick is given at the console.
static TimeSpan? ParseDuration(string text)
{
    text = text.Trim().ToLowerInvariant();
    if (text.Length < 2 || !double.TryParse(text[..^1], System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var amount) || amount <= 0)
        return null;

    return text[^1] switch
    {
        'm' => TimeSpan.FromMinutes(amount),
        'h' => TimeSpan.FromHours(amount),
        'd' => TimeSpan.FromDays(amount),
        'w' => TimeSpan.FromDays(amount * 7),
        _ => null
    };
}

// The schema version line of the console's `db` command.
async Task PrintSchemaVersionAsync()
{
    var options = server.Services.GetRequiredService<DatabaseOptions>();
    var driver = server.Services.GetRequiredService<IDatabaseDriver>();
    try
    {
        var status = await driver.GetSchemaStatusAsync(options, CancellationToken.None);
        Console.WriteLine(status.Pending.Count == 0
            ? $"  schema:    version {status.CurrentVersion} (current)"
            : $"  schema:    version {status.CurrentVersion}, {status.Pending.Count} migration(s) pending");
    }
    catch (DbException ex)
    {
        Console.WriteLine($"  schema:    could not be read ({ex.Message})");
    }
}

// `ServerCli migrate --script`: the pending migrations' SQL for the configured database, on stdout.
static async Task<int> PrintMigrationScriptAsync(ServerConfig config)
{
    var options = new DatabaseOptions();
    config.ApplyTo(options);

    try
    {
        if (DatabaseDriverRegistry.Resolve(options.Provider) is not RelationalDatabaseDriver driver)
        {
            Console.Error.WriteLine($"The '{options.Provider}' database module has no SQL to print.");
            return 1;
        }

        var status = await driver.GetSchemaStatusAsync(options, CancellationToken.None);
        if (status.IsNewerThanServer)
        {
            Console.Error.WriteLine(
                $"The database is at schema version {status.CurrentVersion}, newer than this build knows ({status.LatestVersion}).");
            return 1;
        }

        if (status.Pending.Count == 0)
        {
            Console.Error.WriteLine($"The database is already at schema version {status.CurrentVersion}; there is nothing to apply.");
            return 0;
        }

        Console.Write(driver.MigrationScript(status));
        return 0;
    }
    catch (Exception ex) when (ex is InvalidOperationException or DbException or NotSupportedException)
    {
        Console.Error.WriteLine($"Cannot read the database's schema version: {ex.Message}");
        return 1;
    }
}
