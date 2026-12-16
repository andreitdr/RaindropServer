using System.Collections.Concurrent;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using RaindropServer.Channels;
using RaindropServer.Channels.Text;
using RaindropServer.Channels.Voice;
using RaindropServer.E2ee;
using RaindropServer.Events;
using RaindropServer.Grpc.Mapping;
using RaindropServer.Members;
using RaindropServer.Notifications;
using RaindropServer.Roles;
using static RaindropServer.Grpc.Mapping.Wire;
using Proto = RaindropServer.Grpc.Protocol;

namespace RaindropServer.Grpc.Events;

/// <summary>
/// Turns each event into one <c>ConnectResponse</c> for the gRPC stream: a built-in event type becomes
/// its own case of <c>ServerEvent</c>, and anything else is a plugin's, carried as <c>PluginEvent</c> —
/// which needs its payload to be a protobuf message, since that is the only encoding the stream has.
/// </summary>
public sealed class ProtobufEventEncoder : IEventEncoder
{
    private readonly ConcurrentDictionary<string, bool> _unencodable = new();

    /// <inheritdoc />
    public object? Encode<T>(ServerEvent<T> serverEvent)
    {
        var wire = Map(serverEvent.Type, serverEvent.Data);

        if (wire is null)
        {
            // Said once per type: a plugin publishing something the stream cannot carry would otherwise
            // fill the log with every publish.
            if (_unencodable.TryAdd(serverEvent.Type, true))
                Console.Error.WriteLine(
                    $"[raindrop] Event '{serverEvent.Type}' ({typeof(T).Name}) cannot travel on the event stream: " +
                    "a plugin's event payload must be a protobuf message. Clients will not receive it.");

            return null;
        }

        return new Proto.ConnectResponse { Event = wire };
    }

    private static Proto.ServerEvent? Map(string type, object? data) => (type, data) switch
    {
        (ServerEventTypes.Ready, ReadyEvent ready) => new() { Ready = ready.ToProto() },

        (ServerEventTypes.MessageCreated, ChannelMessage message) => new() { MessageCreated = message.ToProto() },
        (ServerEventTypes.MessageDeleted, ChannelMessage message) => new() { MessageDeleted = message.ToProto() },
        (MessageUpdateService.MessageUpdated, MessageUpdateRecord update) => new() { MessageUpdated = update.ToProto() },
        (MessageUpdateService.MessageUpdateRemoved, MessageUpdateRemovedEvent removed) => new()
        {
            MessageUpdateRemoved = new Proto.MessageUpdateRemovedEvent
            {
                ChannelId = Text(removed.ChannelId), MessageId = Text(removed.MessageId), UpdateId = Text(removed.UpdateId)
            }
        },
        (TypingService.Typing, TypingEvent typing) => new()
        {
            Typing = new Proto.TypingEvent { ChannelId = Text(typing.ChannelId), UserId = Text(typing.UserId) }
        },
        (MessagePinService.PinsUpdated, PinsEvent pins) => new()
        {
            PinsUpdated = new Proto.PinsEvent
            {
                ChannelId = Text(pins.ChannelId), Pins = { pins.Pins.Select(pin => pin.ToProto()) }
            }
        },
        (MessageReportService.MessageReported, MessageReportSummary report) => new() { MessageReported = report.ToProto() },
        (MessageReportService.MessageReportUpdated, MessageReportSummary report) => new() { MessageReportUpdated = report.ToProto() },

        (ServerEventTypes.ChannelCreated, ChannelSummary channel) => new() { ChannelCreated = channel.ToProto() },
        (ServerEventTypes.ChannelRenamed, ChannelSummary channel) => new() { ChannelRenamed = channel.ToProto() },
        (ChannelLayoutService.ChannelUpdated, ChannelSummary channel) => new() { ChannelUpdated = channel.ToProto() },
        (ChannelLayoutService.LayoutUpdated, ChannelLayout layout) => new() { ChannelLayout = layout.ToProto() },
        (ServerEventTypes.ChannelDeleted, ChannelDeletedEvent deleted) =>
            new() { ChannelDeleted = new Proto.ChannelDeletedEvent { ChannelId = Text(deleted.ChannelId) } },

        (ServerEventTypes.MemberJoined, MemberEvent member) => new() { MemberJoined = member.ToProto() },
        (ServerEventTypes.MemberRenamed, MemberEvent member) => new() { MemberRenamed = member.ToProto() },
        (ServerEventTypes.MemberLeft, MemberEvent member) => new() { MemberLeft = member.ToProto() },
        (ServerEventTypes.MemberPresence, MemberPresenceEvent presence) => new()
        {
            MemberPresence = new Proto.MemberPresenceEvent { UserId = Text(presence.UserId), Presence = Presence(presence.Presence) }
        },
        (ServerEventTypes.MemberRoles, MemberRolesEvent roles) => new()
        {
            MemberRoles = new Proto.MemberRolesEvent
            {
                UserId = Text(roles.UserId), RoleId = Text(roles.RoleId), Assigned = roles.Assigned
            }
        },
        (MemberProfileService.ProfileUpdated, MemberProfileEvent profile) => new()
        {
            MemberProfile = new Proto.MemberProfileEvent
            {
                UserId = Text(profile.UserId),
                UpdatedAt = profile.UpdatedAt is { } at ? Timestamp.FromDateTime(at) : null
            }
        },

        (ServerEventTypes.RoleCreated, RoleSummary role) => new() { RoleCreated = role.ToProto() },
        (ServerEventTypes.RoleUpdated, RoleSummary role) => new() { RoleUpdated = role.ToProto() },
        (ServerEventTypes.RoleDeleted, RoleDeletedEvent deleted) =>
            new() { RoleDeleted = new Proto.RoleDeletedEvent { RoleId = Text(deleted.RoleId) } },

        (ServerEventTypes.VoiceState, VoiceParticipant participant) => new() { VoiceState = participant.ToProto() },
        (ServerEventTypes.VoiceLeft, VoiceLeftEvent left) => new()
        {
            VoiceLeft = new Proto.VoiceLeftEvent
            {
                ChannelId = Text(left.ChannelId), UserId = Text(left.UserId), Reason = left.Reason
            }
        },

        (E2eeEventTypes.DeviceAdded, DeviceEvent device) => new() { DeviceAdded = Device(device) },
        (E2eeEventTypes.DeviceRevoked, DeviceEvent device) => new() { DeviceRevoked = Device(device) },
        (E2eeEventTypes.IdentityReset, IdentityResetEvent reset) =>
            new() { IdentityReset = new Proto.IdentityResetEvent { UserId = Text(reset.UserId), Reason = reset.Reason.ToProto() } },
        (DeliveryEventTypes.Handshake, HandshakeEvent handshake) => new()
        {
            Handshake = new Proto.HandshakeEvent
            {
                ChannelId = Text(handshake.ChannelId), Epoch = handshake.Epoch, Message = Bytes(handshake.Message)
            }
        },
        (DeliveryEventTypes.Welcome, WelcomeEvent welcome) => new()
        {
            Welcome = new Proto.WelcomeEvent { ChannelId = Text(welcome.ChannelId), DeviceId = Text(welcome.DeviceId) }
        },
        (DeliveryEventTypes.GroupReconcile, GroupReconcileEvent reconcile) =>
            new() { GroupReconcile = new Proto.GroupReconcileEvent { ChannelId = Text(reconcile.ChannelId) } },
        (DeliveryEventTypes.GroupReset, GroupResetEvent reset) => new()
        {
            GroupReset = new Proto.GroupResetEvent { ChannelId = Text(reset.ChannelId), Generation = reset.Generation }
        },
        (DeliveryEventTypes.KeyPackagesLow, KeyPackagesLowEvent low) => new()
        {
            KeyPackagesLow = new Proto.KeyPackagesLowEvent { DeviceId = Text(low.DeviceId), Remaining = low.Remaining }
        },
        (E2eeEventTypes.RecoveryChanged, RecoveryChangedEvent recovery) => new()
        {
            RecoveryChanged = new Proto.RecoveryChangedEvent { Recoveries = { recovery.Recoveries.Select(r => r.ToProto()) } }
        },

        (NotificationEventTypes.ReadMarkersUpdated, ReadMarkersEvent markers) => new()
        {
            ReadMarkersUpdated = new Proto.ReadMarkersEvent { Markers = { markers.Markers.Select(marker => marker.ToProto()) } }
        },
        (NotificationEventTypes.MuteUpdated, MuteChange change) => new() { MuteUpdated = change.ToProto() },

        // Anything else is a plugin's. A built-in type arriving with an unexpected payload falls through
        // to here too, and is refused below unless that payload happens to be a protobuf message.
        (_, IMessage message) => new() { Plugin = new Proto.PluginEvent { Type = type, Data = message.ToByteString() } },
        _ => null
    };

    private static Proto.DeviceEvent Device(DeviceEvent device) => new()
    {
        UserId = Text(device.UserId), DeviceId = Text(device.DeviceId), Certificate = Bytes(device.Certificate)
    };
}
