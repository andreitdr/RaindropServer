using RaindropServer.Attachments;
using RaindropServer.Channels;
using RaindropServer.Channels.Text;
using RaindropServer.Channels.Voice;
using RaindropServer.E2ee;
using RaindropServer.Events;
using RaindropServer.Members;
using RaindropServer.Notifications;
using RaindropServer.Roles;
using RaindropServer.Users;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using static RaindropServer.Grpc.Mapping.Wire;
using Proto = RaindropServer.Grpc.Protocol;

namespace RaindropServer.Grpc.Mapping;

/// <summary>
/// The library's contracts as protobuf messages. One direction only: what the domain returns, on its way
/// out. Requests are read field by field in the services, where each one's checks belong.
/// </summary>
/// <remarks>
/// proto3 refuses null for a field, so every optional value is set only when there is one — absent on
/// the wire is how null travels.
/// </remarks>
internal static class ToWire
{
    // ── Users ────────────────────────────────────────────────────────────────

    public static Proto.UserProfile ToProto(this UserProfile profile)
    {
        var message = new Proto.UserProfile
        {
            UserId = Text(profile.UserId),
            Username = profile.Username,
            State = UserState(profile.State),
            CreatedAt = Time(profile.CreatedAtUtc)
        };

        if (profile.LastLoginAtUtc is { } lastLogin)
            message.LastLoginAt = Time(lastLogin);

        return message;
    }

    public static Proto.PublicUserProfile ToProto(this PublicUserProfile profile)
    {
        var message = new Proto.PublicUserProfile { UserId = Text(profile.UserId), State = UserState(profile.State) };

        if (profile.Username is { } username)
            message.Username = username;

        return message;
    }

    public static Proto.Session ToProto(this SessionResponse session) => new()
    {
        User = session.User.ToProto(),
        Token = session.Token,
        ExpiresAt = Time(session.ExpiresAtUtc)
    };

    public static Proto.PendingRecovery ToProto(this PendingRecovery recovery) => new()
    {
        DeviceId = Text(recovery.DeviceId),
        RequestedAt = Time(recovery.RequestedAtUtc),
        EligibleAt = Time(recovery.EligibleAtUtc)
    };

    // ── Members ──────────────────────────────────────────────────────────────

    public static Proto.Member ToProto(this Member member) => new()
    {
        UserId = Text(member.UserId),
        Username = member.Username,
        Presence = Presence(member.Presence),
        ProfileUpdatedAt = member.ProfileUpdatedAt is { } updated ? Timestamp.FromDateTime(updated) : null
    };

    public static Proto.MemberProfile ToProto(this MemberProfileRecord profile) => new()
    {
        UserId = Text(profile.UserId),
        SealedProfile = ByteString.CopyFrom(profile.SealedProfile),
        UpdatedAt = Timestamp.FromDateTime(profile.UpdatedAt)
    };

    // ── Roles ────────────────────────────────────────────────────────────────

    public static Proto.Role ToProto(this RoleSummary role) => new()
    {
        RoleId = Text(role.RoleId),
        Name = role.Name,
        Kind = RoleKind(role.Kind),
        Position = role.Position,
        Permissions = { role.Permissions },
        CreatedAt = Time(role.CreatedAtUtc)
    };

    // ── Channels ─────────────────────────────────────────────────────────────

    public static Proto.Channel ToProto(this ChannelSummary channel)
    {
        var wire = new Proto.Channel
        {
            ChannelId = Text(channel.ChannelId),
            Type = channel.Type,
            Name = channel.Name,
            CreatedBy = Text(channel.CreatedBy),
            CreatedAt = Time(channel.CreatedAtUtc),
            YourPermissions = { channel.YourPermissions },
            Position = channel.Position
        };

        if (channel.CategoryId is { } category)
            wire.CategoryId = Text(category);
        if (channel.Topic is { } topic)
            wire.Topic = topic;
        if (channel.ParticipantIds is { } participants)
            wire.ParticipantIds.AddRange(participants.Select(Text));
        if (channel.DisappearAfterSeconds is { } seconds)
            wire.DisappearAfterSeconds = (uint)seconds;

        return wire;
    }

    public static Proto.ChannelCategory ToProto(this ChannelCategoryRecord category) => new()
    {
        CategoryId = Text(category.CategoryId),
        Name = category.Name,
        Position = category.Position
    };

    public static Proto.ChannelPlacement ToProto(this ChannelPlacement placement)
    {
        var wire = new Proto.ChannelPlacement { ChannelId = Text(placement.ChannelId), Position = placement.Position };
        if (placement.CategoryId is { } category)
            wire.CategoryId = Text(category);
        return wire;
    }

    public static Proto.ChannelLayout ToProto(this ChannelLayout layout) => new()
    {
        Categories = { layout.Categories.Select(category => category.ToProto()) },
        Channels = { layout.Channels.Select(placement => placement.ToProto()) }
    };

    // ── Text ─────────────────────────────────────────────────────────────────

    public static Proto.ChannelMessage ToProto(this ChannelMessage message)
    {
        var wire = new Proto.ChannelMessage
        {
            MessageId = Text(message.MessageId),
            ChannelId = Text(message.ChannelId),
            AuthorId = Text(message.AuthorId),
            SentAt = Time(message.SentAtUtc),
            Deleted = message.Deleted
        };

        if (message.Content is { } content)
            wire.Content = content;
        if (message.DeletedAtUtc is { } deletedAt)
            wire.DeletedAt = Time(deletedAt);
        if (message.DeletedBy is { } deletedBy)
            wire.DeletedBy = Text(deletedBy);
        if (message.Ciphertext is { } ciphertext)
            wire.Ciphertext = Bytes(ciphertext);
        if (message.Epoch is { } epoch)
            wire.Epoch = epoch;
        if (message.SenderDeviceId is { } device)
            wire.SenderDeviceId = Text(device);
        if (message.Attachments is { } attachments)
            wire.Attachments.Add(attachments.Select(ToProto));
        if (message.Updates is { } updates)
            wire.Updates.Add(updates.Select(ToProto));
        if (message.ExpiresAtUtc is { } expires)
            wire.ExpiresAt = Time(expires);

        return wire;
    }

    public static Proto.MessageUpdate ToProto(this MessageUpdateRecord update) => new()
    {
        UpdateId = Text(update.UpdateId),
        MessageId = Text(update.MessageId),
        ChannelId = Text(update.ChannelId),
        AuthorId = Text(update.AuthorId),
        SentAt = Time(update.SentAtUtc),
        Ciphertext = Bytes(update.Ciphertext),
        Epoch = update.Epoch,
        SenderDeviceId = Text(update.SenderDeviceId),
        ExpiresAt = update.ExpiresAtUtc is { } expires ? Time(expires) : null
    };

    public static Proto.MessagePin ToProto(this MessagePinRecord pin) => new()
    {
        MessageId = Text(pin.MessageId),
        ChannelId = Text(pin.ChannelId),
        PinnedBy = Text(pin.PinnedBy),
        PinnedAt = Time(pin.PinnedAtUtc)
    };

    public static Proto.MessageAttachment ToProto(this MessageAttachment attachment)
    {
        var wire = new Proto.MessageAttachment
        {
            AttachmentId = Text(attachment.AttachmentId),
            Kind = AttachmentKind(attachment.Kind),
            Extension = attachment.Extension,
            CiphertextSize = attachment.CiphertextSize
        };

        if (attachment.CiphertextSha256 is { } hash)
            wire.CiphertextSha256 = Bytes(hash);

        return wire;
    }

    public static Proto.MessageReport ToProto(this MessageReportSummary report)
    {
        var wire = new Proto.MessageReport
        {
            ReportId = Text(report.ReportId),
            MessageId = Text(report.MessageId),
            ChannelId = Text(report.ChannelId),
            AuthorId = Text(report.AuthorId),
            SenderDeviceId = Text(report.SenderDeviceId),
            ReporterId = Text(report.ReporterId),
            Body = report.Body,
            MessageSentAt = Time(report.MessageSentAtUtc),
            ReportedAt = Time(report.ReportedAtUtc),
            Status = ReportStatus(report.Status),
            Direct = report.Direct
        };

        if (report.Reason is { } reason)
            wire.Reason = reason;
        if (report.ResolvedBy is { } resolvedBy)
            wire.ResolvedBy = Text(resolvedBy);
        if (report.ResolvedAtUtc is { } resolvedAt)
            wire.ResolvedAt = Time(resolvedAt);
        if (report.ResolutionNote is { } note)
            wire.ResolutionNote = note;

        foreach (var file in report.Files ?? [])
        {
            var reported = new Proto.ReportedFile
            {
                AttachmentId = Text(file.AttachmentId),
                Kind = AttachmentKind(file.Kind),
                Extension = file.Extension,
                CiphertextSize = file.CiphertextSize,
                CiphertextSha256 = Bytes(file.CiphertextSha256)
            };
            if (file.Key is { } key)
                reported.Key = Bytes(key);
            wire.Files.Add(reported);
        }

        return wire;
    }

    // ── Voice ────────────────────────────────────────────────────────────────

    public static Proto.VoiceParticipant ToProto(this VoiceParticipant participant) => new()
    {
        ChannelId = Text(participant.ChannelId),
        UserId = Text(participant.UserId),
        SelfMute = participant.SelfMute,
        SelfDeaf = participant.SelfDeaf,
        ServerMute = participant.ServerMute,
        Suppressed = participant.Suppressed,
        Connected = participant.Connected,
        JoinedAt = Time(participant.JoinedAtUtc),
        CameraOn = participant.CameraOn,
        CameraSuppressed = participant.CameraSuppressed,
        ScreenShareOn = participant.ScreenShareOn,
        ScreenShareKind = ScreenShareKind(participant.ScreenShareKind),
        ScreenShareAudio = participant.ScreenShareAudio,
        ScreenShareSuppressed = participant.ScreenShareSuppressed
    };

    // ── E2EE ─────────────────────────────────────────────────────────────────

    public static Proto.Device ToProto(this DeviceSummary device) => new()
    {
        DeviceId = Text(device.DeviceId),
        Certificate = Bytes(device.Certificate),
        CreatedAt = Time(device.CreatedAtUtc)
    };

    public static Proto.UserDevices ToProto(this UserDevices user)
    {
        var wire = new Proto.UserDevices { UserId = Text(user.UserId), Devices = { user.Devices.Select(ToProto) } };

        if (user.IdentityKey is { } key)
            wire.IdentityKey = Bytes(key);
        if (user.ResetAtUtc is { } reset)
        {
            wire.IdentityResetAt = Time(reset);
            wire.IdentityResetReason = user.ResetReason.ToProto();
        }

        return wire;
    }

    public static Proto.IdentityResetReason ToProto(this IdentityResetReason reason) => reason switch
    {
        IdentityResetReason.Claimed => Proto.IdentityResetReason.Claimed,
        IdentityResetReason.RecoveryWords => Proto.IdentityResetReason.RecoveryWords,
        _ => Proto.IdentityResetReason.Unspecified
    };

    public static Proto.RecoveryAuthority ToProto(this RecoveryAuthority authority) => new()
    {
        LookupId = authority.LookupId, PublicKey = Bytes(authority.PublicKey), SealedKey = Bytes(authority.SealedKey)
    };

    /// <summary>An absent message reads as an empty authority, which the services refuse as malformed.</summary>
    public static RecoveryAuthority ToCore(this Proto.RecoveryAuthority? authority) => new(
        authority?.LookupId ?? "", authority?.PublicKey.ToByteArray() ?? [], authority?.SealedKey.ToByteArray() ?? []);

    public static Proto.GroupState ToProto(this GroupStateResponse state)
    {
        var wire = new Proto.GroupState
        {
            ChannelId = Text(state.ChannelId),
            Epoch = state.Epoch,
            GroupInfoEpoch = state.GroupInfoEpoch,
            Generation = state.Generation
        };

        if (state.GroupInfo is { } info)
            wire.GroupInfo = Bytes(info);

        return wire;
    }

    public static Proto.DeviceRef ToProto(this DeviceRef device) => new()
    {
        UserId = Text(device.UserId),
        DeviceId = Text(device.DeviceId)
    };

    public static Proto.GroupReset ToProto(this MlsGroupResetRecord reset)
    {
        var wire = new Proto.GroupReset
        {
            Generation = reset.Generation,
            ResetAt = Time(reset.ResetAtUtc),
            RequestedByUserId = Text(reset.RequestedByUserId),
            RequestedByDeviceId = Text(reset.RequestedByDeviceId),
            ReportedKind = reset.ReportedKind ?? "",
            ReportedEpoch = reset.ReportedEpoch ?? 0
        };

        if (reset.ReportedSha256 is { } digest)
            wire.ReportedSha256 = Bytes(digest);
        if (reset.SenderUserId is { } sender)
            wire.ReportedSenderUserId = Text(sender);
        if (reset.SenderDeviceId is { } device)
            wire.ReportedSenderDeviceId = Text(device);

        return wire;
    }

    public static Proto.GroupBan ToProto(this MlsGroupBanRecord ban) => new()
    {
        UserId = Text(ban.UserId),
        DeviceId = ban.DeviceId is { } device ? Text(device) : "",
        BannedByUserId = Text(ban.BannedBy),
        BannedAt = Time(ban.BannedAtUtc)
    };

    public static Proto.PendingWelcome ToProto(this PendingWelcome welcome) => new()
    {
        WelcomeId = Text(welcome.WelcomeId),
        ChannelId = Text(welcome.ChannelId),
        Epoch = welcome.Epoch,
        Welcome = Bytes(welcome.Welcome)
    };

    // ── Attachments ──────────────────────────────────────────────────────────

    public static Proto.AttachmentPolicy ToProto(this AttachmentPolicyResponse policy, int frameBytes)
    {
        var wire = new Proto.AttachmentPolicy
        {
            Enabled = policy.Enabled,
            MaximumFileBytes = policy.MaximumFileBytes,
            MaximumFileBytesByExtension = { policy.MaximumFileBytesByExtension.ToDictionary() },
            BlockedExtensions = { policy.BlockedExtensions },
            AllowFilesWithoutExtension = policy.AllowFilesWithoutExtension,
            MaximumFilesPerMessage = policy.MaximumFilesPerMessage,
            MaximumThumbnailBytes = policy.MaximumThumbnailBytes,
            PreviewExtensions = { policy.PreviewExtensions },
            PreviewAutoLoadMaximumBytes = policy.PreviewAutoLoadMaximumBytes,
            UploadFrameBytes = frameBytes
        };

        if (policy.AllowedExtensions is { } allowed)
            wire.AllowedExtensions = new Proto.ExtensionList { Extensions = { allowed } };

        return wire;
    }

    public static Proto.UploadStatus ToProto(this UploadStatus status, int frameBytes) => new()
    {
        AttachmentId = Text(status.AttachmentId),
        State = UploadState(status.State),
        CiphertextSize = status.CiphertextSize,
        ReceivedSize = status.ReceivedSize,
        FrameBytes = frameBytes,
        ExpiresAt = Time(status.ExpiresAtUtc)
    };

    // ── Events ───────────────────────────────────────────────────────────────

    public static Proto.ReadyEvent ToProto(this ReadyEvent ready) => new()
    {
        UserId = Text(ready.UserId),
        ProtocolVersion = ready.ProtocolVersion,
        HeartbeatInterval = Duration.FromTimeSpan(ready.HeartbeatInterval)
    };

    public static Proto.Ban ToProto(this BanView view)
    {
        var wire = new Proto.Ban
        {
            UserId = Text(view.Ban.UserId),
            Kind = view.Ban.Kind == RemovalKind.Kick ? Proto.RemovalKind.Kick : Proto.RemovalKind.Ban,
            RemovedAt = Time(view.Ban.RemovedAtUtc)
        };

        if (view.Username is { } username)
            wire.Username = username;
        if (view.Ban.UntilUtc is { } until)
            wire.Until = Time(until);
        if (view.Ban.Reason is { } reason)
            wire.Reason = reason;
        if (view.Ban.RemovedBy is { } by)
            wire.RemovedBy = Text(by);

        return wire;
    }

    public static Proto.Invite ToProto(this InviteRecord invite)
    {
        var wire = new Proto.Invite
        {
            InviteId = Text(invite.InviteId),
            CreatedAt = Time(invite.CreatedAtUtc),
            Uses = invite.Uses
        };

        if (invite.CreatedBy is { } by)
            wire.CreatedBy = Text(by);
        if (invite.ExpiresAtUtc is { } expires)
            wire.ExpiresAt = Time(expires);
        if (invite.MaxUses is { } max)
            wire.MaxUses = max;

        return wire;
    }

    public static Proto.MemberEvent ToProto(this MemberEvent member)
    {
        var wire = new Proto.MemberEvent { UserId = Text(member.UserId) };

        if (member.Username is { } username)
            wire.Username = username;
        if (member.Reason is { } reason)
            wire.Reason = reason;

        return wire;
    }

    // ── Notifications ────────────────────────────────────────────────────────

    public static Proto.MessagePosition ToProto(this MessagePosition position) => new()
    {
        SentAt = Time(position.SentAtUtc),
        MessageId = position.MessageId is { } id ? Text(id) : ""
    };

    public static Proto.Mute ToProto(this NotificationMute mute)
    {
        var wire = new Proto.Mute();

        if (mute.UntilUtc is { } until)
            wire.Until = Time(until);

        return wire;
    }

    public static Proto.ChannelNotificationState ToProto(this ChannelNotificationState state)
    {
        var wire = new Proto.ChannelNotificationState
        {
            ChannelId = Text(state.ChannelId),
            ReadUpTo = state.ReadUpTo.ToProto()
        };

        if (state.Latest is { } latest)
            wire.Latest = latest.ToProto();
        if (state.Mute is { } mute)
            wire.Mute = mute.ToProto();

        return wire;
    }

    public static Proto.ReadMarker ToProto(this ReadMarker marker) => new()
    {
        ChannelId = Text(marker.ChannelId),
        ReadUpTo = marker.ReadUpTo.ToProto()
    };

    public static Proto.NotificationScope ToScope(this MuteChange change) =>
        change.ScopeId == NotificationScope.Server
            ? new Proto.NotificationScope { Server = new Proto.ServerScope() }
            : new Proto.NotificationScope { ChannelId = Text(change.ScopeId) };

    public static Proto.MuteEvent ToProto(this MuteChange change)
    {
        var wire = new Proto.MuteEvent { Scope = change.ToScope() };

        if (change.Mute is { } mute)
            wire.Mute = mute.ToProto();

        return wire;
    }
}
