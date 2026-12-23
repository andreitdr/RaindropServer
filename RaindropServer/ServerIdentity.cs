namespace RaindropServer;

/// <summary>
/// What a client can learn about this server before it has an account here — enough to decide
/// whether it trusts the connection, and what this server offers.
/// </summary>
/// <param name="ProtocolVersion">The Raindrop protocol this server speaks.</param>
/// <param name="TlsFingerprint">
/// The SHA-256 fingerprint of the certificate this server presents, or null when it could not be read. A client pins this the first time it connects and refuses to continue if it
/// changes later — unless <paramref name="TlsBindingSignature"/> shows the pinned
/// <paramref name="IdentityKey"/> vouches for the new one.
/// </param>
/// <param name="IdentityKey">
/// The server's long-lived public key (an uncompressed P-256 point), which a client pins alongside
/// the fingerprint. See <see cref="Security.ServerIdentityKey"/>.
/// </param>
/// <param name="TlsBindingSignature">
/// <paramref name="IdentityKey"/>'s signature over <paramref name="TlsFingerprint"/>, or null when
/// either is missing.
/// </param>
public sealed record ServerIdentity(
    string ProtocolVersion,
    string? TlsFingerprint,
    byte[]? IdentityKey = null,
    byte[]? TlsBindingSignature = null)
{
    /// <summary>
    /// The protocol version this build implements. 2 is <c>raindrop.v1</c> over gRPC; 1 was the
    /// REST/JSON API, which this build no longer serves.
    /// </summary>
    public const string CurrentProtocolVersion = "2";

    /// <summary>
    /// Optional features this server offers, as open strings a plugin may add to — a client checks
    /// for one before it relies on the feature, instead of reading it off the protocol version.
    /// </summary>
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    /// <summary>Advertised when the server signs its certificate with <see cref="IdentityKey"/>.</summary>
    public const string TlsIdentityBindingCapability = "tls.identity-binding.v1";

    /// <summary>
    /// Advertised when the server keeps end-to-end encryption identities: devices, identity keys,
    /// session binding, key backups and device linking (<c>DeviceService</c>).
    /// </summary>
    public const string E2eeDevicesCapability = "e2ee.devices.v1";

    /// <summary>
    /// Advertised when the server runs the MLS delivery service for channel groups
    /// (<c>DeliveryService</c>: groups, key packages, Welcomes).
    /// </summary>
    public const string E2eeDeliveryCapability = "e2ee.delivery.v1";

    /// <summary>
    /// Advertised when a channel's group can be reset to a new generation (<c>DeliveryService.ResetGroup</c>,
    /// the <c>generation</c> fields, <c>e2ee.group.reset</c>), and every commit is attributed to the
    /// device that submitted it. A client that sees it follows generations; one that does not keeps
    /// to generation 0, which is every group on a server without it.
    /// </summary>
    public const string E2eeGroupResetCapability = "e2ee.group-reset.v1";

    /// <summary>
    /// Advertised when a person can replace their identity here with their recovery words: the recovery
    /// authority calls and <c>CompleteAuthRequest.identity_replacement</c>.
    /// </summary>
    public const string IdentityReplacementCapability = "identity.replacement.v1";

    /// <summary>
    /// Advertised when calls on this server are end-to-end encrypted: clients encrypt their media with
    /// a key from the voice channel's MLS group, so the media server forwards audio it cannot hear.
    /// A client refuses to join a call it cannot encrypt on a server that says this.
    /// </summary>
    public const string E2eeVoiceCapability = "e2ee.voice.v1";

    /// <summary>
    /// Advertised when calls on this server carry camera video as well as voice: a member with the
    /// <c>video</c> permission may turn their camera on, within the server's cap on how many cameras
    /// one call carries at once. Encryption is the same key and the same guarantee as
    /// <see cref="E2eeVoiceCapability"/> — one key per call, covering voice and camera alike.
    /// </summary>
    /// <remarks>
    /// A new capability rather than a protocol version bump, which is how every additive feature is
    /// announced: a client too old to know it simply shows no camera button.
    /// </remarks>
    public const string VoiceVideoCapability = "voice.video.v1";

    /// <summary>
    /// Advertised when calls on this server carry screen sharing: a member with the
    /// <c>screen_share</c> permission may share a screen or a window, and a window's own sound, within
    /// the server's cap on how many shares one call carries at once. The same key and the same
    /// guarantee as <see cref="E2eeVoiceCapability"/> again.
    /// </summary>
    /// <remarks>
    /// Separate from <see cref="VoiceVideoCapability"/> because an owner can switch either off without
    /// the other, and a client has to know which buttons to offer.
    /// </remarks>
    public const string VoiceScreenCapability = "voice.screen.v1";

    /// <summary>
    /// Advertised when members may add end-to-end encrypted files to messages
    /// (<c>AttachmentService</c>, and <c>attachment_ids</c> on <c>SendEncryptedMessage</c>). Left out when the
    /// owner has switched attachments off.
    /// </summary>
    public const string AttachmentsCapability = "attachments.v1";

    /// <summary>
    /// Advertised when the server keeps each account's read markers and mutes, lets an event stream be
    /// hidden from presence, and can push to phones (<c>NotificationService</c>).
    /// </summary>
    public const string NotificationsCapability = "notifications.v1";

    /// <summary>
    /// Advertised when history can be read around a message and forward from a cursor
    /// (<c>GetHistoryRequest.around_message_id</c> and <c>after</c>).
    /// </summary>
    public const string HistoryAroundCapability = "history.around.v1";

    /// <summary>
    /// Advertised when messages can be edited and reacted to (<c>TextChannelService.SendMessageUpdate</c>).
    /// </summary>
    public const string MessageUpdatesCapability = "messages.updates.v1";

    /// <summary>
    /// Advertised when members can say they are writing (<c>TextChannelService.NotifyTyping</c>).
    /// </summary>
    public const string TypingCapability = "typing.v1";

    /// <summary>
    /// Advertised when messages can be pinned to their channel (<c>TextChannelService.PinMessage</c>).
    /// </summary>
    public const string PinsCapability = "messages.pins.v1";

    /// <summary>
    /// Advertised when channels have topics and can be put in order and in categories
    /// (<c>ChannelService.ArrangeChannels</c> and the calls beside it).
    /// </summary>
    public const string ChannelLayoutCapability = "channels.layout.v1";

    /// <summary>
    /// Advertised while members may open direct channels (<c>ChannelService.OpenDirect</c>); a server whose
    /// owner turned direct messages off leaves it out.
    /// </summary>
    public const string DirectMessagesCapability = "channels.direct.v1";

    /// <summary>
    /// The server keeps members' sealed profiles: <c>SetProfile</c>, <c>GetProfiles</c>, the roster's
    /// <c>profile_updated_at</c> and the <c>member_profile</c> event.
    /// </summary>
    public const string ProfilesCapability = "members.profiles.v1";

    /// <summary>
    /// Text channels can make their messages disappear: <c>SetDisappearingMessages</c>,
    /// <c>Channel.disappear_after_seconds</c> and each message's <c>expires_at</c>.
    /// </summary>
    public const string DisappearingMessagesCapability = "messages.disappearing.v1";

    /// <summary>
    /// Administrators review reports: a status on each, <c>ResolveReport</c>, a paged and filtered
    /// <c>ListReports</c> that lists every channel's with no channel named, and the
    /// <c>message_report_updated</c> event.
    /// </summary>
    public const string ReportsCapability = "moderation.reports.v1";

    /// <summary>
    /// A report can reveal the keys of the message's files, so administrators can open them:
    /// <c>ReportMessageRequest.revealed_files</c>, <c>MessageReport.files</c> and
    /// <c>DownloadRequest.report_id</c>. A message of files with no caption can be reported too.
    /// </summary>
    public const string ReportFilesCapability = "moderation.report_files.v1";
}
