using Grpc.Core;
using RaindropServer.Grpc.Mapping;
using RaindropServer.Notifications;
using static RaindropServer.Grpc.Mapping.Wire;
using Proto = RaindropServer.Grpc.Protocol;

namespace RaindropServer.Grpc.Services;

/// <summary>Read markers, mutes and push targets; every rule is <see cref="NotificationService"/>'s.</summary>
public sealed class NotificationGrpcService : Proto.NotificationService.NotificationServiceBase
{
    private readonly NotificationService _notifications;

    public NotificationGrpcService(NotificationService notifications) => _notifications = notifications;

    public override async Task<Proto.GetNotificationStateResponse> GetNotificationState(
        Proto.GetNotificationStateRequest request, ServerCallContext context)
    {
        var state = await _notifications.GetStateAsync(context.Session(), context.CancellationToken);

        var response = new Proto.GetNotificationStateResponse
        {
            Channels = { state.Channels.Select(channel => channel.ToProto()) }
        };

        if (state.ServerMute is { } mute)
            response.ServerMute = mute.ToProto();

        return response;
    }

    public override async Task<Proto.MarkChannelReadResponse> MarkChannelRead(
        Proto.MarkChannelReadRequest request, ServerCallContext context) =>
        new()
        {
            Marker = (await _notifications.MarkChannelReadAsync(context.Session(),
                new MarkChannelReadRequest(Id(request.ChannelId, "channel_id"), Id(request.MessageId, "message_id")),
                context.CancellationToken)).ToProto()
        };

    public override async Task<Proto.MarkServerReadResponse> MarkServerRead(
        Proto.MarkServerReadRequest request, ServerCallContext context) =>
        new()
        {
            Markers =
            {
                (await _notifications.MarkServerReadAsync(context.Session(), context.CancellationToken))
                .Select(marker => marker.ToProto())
            }
        };

    public override async Task<Proto.SetMuteResponse> SetMute(Proto.SetMuteRequest request, ServerCallContext context)
    {
        var scope = request.Scope?.ScopeCase switch
        {
            Proto.NotificationScope.ScopeOneofCase.Server => NotificationScope.Server,
            // An empty channel id is Guid.Empty, the server's own scope: refuse it rather than mute everything.
            Proto.NotificationScope.ScopeOneofCase.ChannelId when request.Scope.ChannelId.Length > 0 =>
                Id(request.Scope.ChannelId, "scope.channel_id"),
            _ => throw ApiException.BadRequest("invalid_mute", "Say what to mute: a channel or the server.")
        };

        var change = await _notifications.SetMuteAsync(context.Session(),
            new SetMuteRequest(scope, request.Mute is { } mute
                ? new NotificationMute(mute.Until?.ToDateTime())
                : null),
            context.CancellationToken);

        var response = new Proto.SetMuteResponse { Scope = change.ToScope() };
        if (change.Mute is { } current)
            response.Mute = current.ToProto();

        return response;
    }

    public override async Task<Proto.RegisterPushTargetResponse> RegisterPushTarget(
        Proto.RegisterPushTargetRequest request, ServerCallContext context)
    {
        await _notifications.RegisterPushTargetAsync(context.Session(),
            new RegisterPushTargetRequest(
                request.Platform switch
                {
                    Proto.PushPlatform.Apns => PushPlatform.Apns,
                    Proto.PushPlatform.Fcm => PushPlatform.Fcm,
                    _ => null
                },
                request.GatewayToken,
                request.PayloadKey.ToByteArray(),
                request.Tag),
            context.CancellationToken);

        return new Proto.RegisterPushTargetResponse();
    }

    public override async Task<Proto.UnregisterPushTargetResponse> UnregisterPushTarget(
        Proto.UnregisterPushTargetRequest request, ServerCallContext context)
    {
        await _notifications.UnregisterPushTargetAsync(context.Session(), context.CancellationToken);
        return new Proto.UnregisterPushTargetResponse();
    }
}
