using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using RaindropServer.E2ee;
using RaindropServer.Grpc.Mapping;
using RaindropServer.Members;
using RaindropServer.Notifications;
using RaindropServer.Security;
using RaindropServer.Users;
using static RaindropServer.Grpc.Mapping.Wire;
using Proto = RaindropServer.Grpc.Protocol;

namespace RaindropServer.Grpc.Services;

/// <summary>The handshake: what this server is and how to trust it.</summary>
public sealed class ServerGrpcService : Proto.ServerService.ServerServiceBase
{
    private readonly ServerIdentity _identity;
    private readonly NotificationOptions _notifications;
    private readonly UserOptions _users;

    public ServerGrpcService(ServerIdentity identity, NotificationOptions notifications, UserOptions users)
    {
        _identity = identity;
        _notifications = notifications;
        _users = users;
    }

    [AllowAnonymous]
    public override Task<Proto.GetServerInfoResponse> GetServerInfo(
        Proto.GetServerInfoRequest request, ServerCallContext context)
    {
        var response = new Proto.GetServerInfoResponse
        {
            ProtocolVersion = _identity.ProtocolVersion,
            Capabilities = { _identity.Capabilities }
        };

        if (_identity.TlsFingerprint is { } fingerprint)
            response.TlsFingerprint = fingerprint;
        if (_identity.IdentityKey is { } key)
            response.IdentityKey = Bytes(key);
        if (_identity.TlsBindingSignature is { } signature)
            response.TlsBindingSignature = Bytes(signature);
        if (_notifications.ActiveGateway is { } gateway)
            response.PushGatewayUrl = gateway.ToString();

        response.Registration = RegistrationModeNames.Of(_users.Registration);

        return Task.FromResult(response);
    }
}

/// <summary>Accounts and sessions; every rule is <see cref="UserService"/>'s.</summary>
public sealed class UserGrpcService : Proto.UserService.UserServiceBase
{
    private readonly UserService _users;
    private readonly DeviceAuthService _auth;
    private readonly RequestThrottle _throttle;

    public UserGrpcService(UserService users, DeviceAuthService auth, RequestThrottle throttle)
    {
        _users = users;
        _auth = auth;
        _throttle = throttle;
    }

    [AllowAnonymous]
    public override async Task<Proto.BeginAuthResponse> BeginAuth(Proto.BeginAuthRequest request, ServerCallContext context)
    {
        _throttle.Check(context.Caller());
        var challenge = await _auth.BeginAsync(Id(request.UserId, "user_id"), context.CancellationToken);
        return new Proto.BeginAuthResponse { Nonce = Bytes(challenge.Nonce), ExpiresAt = Time(challenge.ExpiresAtUtc) };
    }

    [AllowAnonymous]
    public override async Task<Proto.CompleteAuthResponse> CompleteAuth(
        Proto.CompleteAuthRequest request, ServerCallContext context)
    {
        _throttle.Check(context.Caller());
        var session = await _auth.CompleteAsync(
            new CompleteAuthRequest(
                Id(request.UserId, "user_id"),
                Id(request.DeviceId, "device_id"),
                request.Nonce.ToByteArray(),
                request.Signature.ToByteArray(),
                OptionalBytes(request.HasCertificate, request.Certificate),
                request.HasUsername ? request.Username : null,
                request.HasAuthenticatorCode ? request.AuthenticatorCode : null,
                request.HasClaimCode ? request.ClaimCode : null,
                request.HasInviteCode ? request.InviteCode : null),
            context.CancellationToken);

        return new Proto.CompleteAuthResponse { Session = session.ToProto() };
    }

    [AllowAnonymous]
    public override async Task<Proto.RequestRecoveryResponse> RequestRecovery(
        Proto.RequestRecoveryRequest request, ServerCallContext context)
    {
        _throttle.Check(context.Caller());
        var recovery = await _auth.RequestRecoveryAsync(
            new RequestRecoveryRequest(
                Id(request.UserId, "user_id"),
                Id(request.DeviceId, "device_id"),
                request.Nonce.ToByteArray(),
                request.Signature.ToByteArray(),
                request.Certificate.IsEmpty ? null : request.Certificate.ToByteArray()),
            context.CancellationToken);

        return new Proto.RequestRecoveryResponse
        {
            RequestedAt = Time(recovery.RequestedAtUtc),
            EligibleAt = Time(recovery.EligibleAtUtc)
        };
    }

    [AllowAnonymous]
    public override async Task<Proto.GetUserStatusResponse> GetUserStatus(
        Proto.GetUserStatusRequest request, ServerCallContext context)
    {
        _throttle.Check(context.Caller());
        var state = await _users.GetStateAsync(Id(request.UserId, "user_id"), context.CancellationToken);

        var response = new Proto.GetUserStatusResponse { UserId = Text(state.UserId), State = UserState(state.State) };
        if (state.Username is { } username)
            response.Username = username;
        if (state.DataExpiresAtUtc is { } expires)
            response.DataExpiresAt = Time(expires);

        return response;
    }

    [AllowAnonymous]
    public override async Task<Proto.CheckUsernameResponse> CheckUsername(
        Proto.CheckUsernameRequest request, ServerCallContext context)
    {
        _throttle.Check(context.Caller());
        var result = await _users.CheckUsernameAsync(request.Username, context.CancellationToken);

        var response = new Proto.CheckUsernameResponse { Username = result.Username, Available = result.Available };
        if (result.Reason is { } reason)
            response.Reason = reason;

        return response;
    }

    [AllowAnonymous]
    public override async Task<Proto.RegisterResponse> Register(Proto.RegisterRequest request, ServerCallContext context)
    {
        _throttle.Check(context.Caller());
        var session = await _users.RegisterAsync(
            new RegisterRequest(
                Id(request.UserId, "user_id"), request.Username, request.Password,
                request.HasInviteCode ? request.InviteCode : null),
            context.CancellationToken);

        return new Proto.RegisterResponse { Session = session.ToProto() };
    }

    [AllowAnonymous]
    public override async Task<Proto.LoginResponse> Login(Proto.LoginRequest request, ServerCallContext context)
    {
        // A password guess is exactly what this limit is for.
        _throttle.Check(context.Caller());
        var session = await _users.LoginAsync(
            new LoginRequest(
                OptionalId(request.HasUserId, request.UserId, "user_id"),
                request.HasUsername ? request.Username : null,
                request.Password),
            context.CancellationToken);

        return new Proto.LoginResponse { Session = session.ToProto() };
    }

    [AllowAnonymous]
    public override async Task<Proto.RejoinResponse> Rejoin(Proto.RejoinRequest request, ServerCallContext context)
    {
        _throttle.Check(context.Caller());
        var session = await _users.RejoinAsync(
            new RejoinRequest(
                OptionalId(request.HasUserId, request.UserId, "user_id"),
                request.HasUsername ? request.Username : null,
                request.Password),
            context.CancellationToken);

        return new Proto.RejoinResponse { Session = session.ToProto() };
    }

    public override async Task<Proto.LogoutResponse> Logout(Proto.LogoutRequest request, ServerCallContext context)
    {
        var result = await _users.LogoutAsync(context.Session(), context.CancellationToken);
        return new Proto.LogoutResponse { Message = result.Message };
    }

    public override async Task<Proto.GetMeResponse> GetMe(Proto.GetMeRequest request, ServerCallContext context) =>
        new() { User = (await _users.GetProfileAsync(context.Session(), context.CancellationToken)).ToProto() };

    public override async Task<Proto.LookupUserResponse> LookupUser(
        Proto.LookupUserRequest request, ServerCallContext context) =>
        new() { User = (await _users.LookupAsync(Id(request.UserId, "user_id"), context.CancellationToken)).ToProto() };

    public override async Task<Proto.ChangePasswordResponse> ChangePassword(
        Proto.ChangePasswordRequest request, ServerCallContext context)
    {
        var session = await _users.ChangePasswordAsync(context.Session(),
            new ChangePasswordRequest(request.CurrentPassword, request.NewPassword), context.CancellationToken);

        return new Proto.ChangePasswordResponse { Session = session.ToProto() };
    }

    public override async Task<Proto.ChangeUsernameResponse> ChangeUsername(
        Proto.ChangeUsernameRequest request, ServerCallContext context)
    {
        var profile = await _users.ChangeUsernameAsync(context.Session(),
            new ChangeUsernameRequest(request.Username), context.CancellationToken);

        return new Proto.ChangeUsernameResponse { User = profile.ToProto() };
    }

    public override async Task<Proto.LeaveServerResponse> LeaveServer(
        Proto.LeaveServerRequest request, ServerCallContext context)
    {
        var result = await _users.LeaveAsync(context.Session(),
            new LeaveRequest(request.Password, request.PreserveData), context.CancellationToken);

        var response = new Proto.LeaveServerResponse { State = UserState(result.State), Message = result.Message };
        if (result.DataExpiresAtUtc is { } expires)
            response.DataExpiresAt = Time(expires);

        return response;
    }
}

/// <summary>The roster.</summary>
public sealed class MemberGrpcService : Proto.MemberService.MemberServiceBase
{
    private readonly MemberService _members;
    private readonly ModerationService _moderation;
    private readonly MemberProfileService _profiles;

    public MemberGrpcService(MemberService members, ModerationService moderation, MemberProfileService profiles)
    {
        _members = members;
        _moderation = moderation;
        _profiles = profiles;
    }

    public override async Task<Proto.SetProfileResponse> SetProfile(
        Proto.SetProfileRequest request, ServerCallContext context)
    {
        var updated = await _profiles.SetAsync(
            context.Session(), request.SealedProfile.ToByteArray(), context.CancellationToken);
        return new Proto.SetProfileResponse { UpdatedAt = updated is { } at ? Timestamp.FromDateTime(at) : null };
    }

    public override async Task<Proto.GetProfilesResponse> GetProfiles(
        Proto.GetProfilesRequest request, ServerCallContext context)
    {
        var ids = request.UserIds.Select(id => Id(id, "user_id")).ToList();
        var profiles = await _profiles.GetAsync(context.Session(), ids, context.CancellationToken);
        return new Proto.GetProfilesResponse { Profiles = { profiles.Select(profile => profile.ToProto()) } };
    }

    public override async Task<Proto.ListMembersResponse> ListMembers(
        Proto.ListMembersRequest request, ServerCallContext context)
    {
        var roster = await _members.ListAsync(context.Session(), context.CancellationToken);
        return new Proto.ListMembersResponse { Members = { roster.Members.Select(member => member.ToProto()) } };
    }

    public override async Task<Proto.RemoveMemberResponse> RemoveMember(
        Proto.RemoveMemberRequest request, ServerCallContext context)
    {
        var kind = request.Kind switch
        {
            Proto.RemovalKind.Kick => RemovalKind.Kick,
            Proto.RemovalKind.Ban => RemovalKind.Ban,
            _ => throw ApiException.BadRequest("invalid_removal", "Say whether this is a kick or a ban.")
        };

        var ban = await _moderation.RemoveAsync(
            context.Session(), Id(request.UserId, "user_id"), kind,
            request.Until?.ToDateTime(), request.HasReason ? request.Reason : null, context.CancellationToken);

        return new Proto.RemoveMemberResponse { Ban = ban.ToProto() };
    }

    public override async Task<Proto.UnbanMemberResponse> UnbanMember(
        Proto.UnbanMemberRequest request, ServerCallContext context) =>
        new()
        {
            Changed = await _moderation.UnbanAsync(context.Session(), Id(request.UserId, "user_id"), context.CancellationToken)
        };

    public override async Task<Proto.ListBansResponse> ListBans(Proto.ListBansRequest request, ServerCallContext context)
    {
        var bans = await _moderation.ListBansAsync(context.Session(), context.CancellationToken);
        return new Proto.ListBansResponse { Bans = { bans.Select(ban => ban.ToProto()) } };
    }

    public override async Task<Proto.CreateInviteResponse> CreateInvite(
        Proto.CreateInviteRequest request, ServerCallContext context)
    {
        var created = await _moderation.CreateInviteAsync(
            context.Session(),
            request.HasMaxUses ? request.MaxUses : null,
            request.ExpiresAt?.ToDateTime(),
            context.CancellationToken);

        return new Proto.CreateInviteResponse { Code = created.Code, Invite = created.Invite.ToProto() };
    }

    public override async Task<Proto.ListInvitesResponse> ListInvites(
        Proto.ListInvitesRequest request, ServerCallContext context)
    {
        var invites = await _moderation.ListInvitesAsync(context.Session(), context.CancellationToken);
        return new Proto.ListInvitesResponse { Invites = { invites.Select(invite => invite.ToProto()) } };
    }

    public override async Task<Proto.RevokeInviteResponse> RevokeInvite(
        Proto.RevokeInviteRequest request, ServerCallContext context) =>
        new()
        {
            Changed = await _moderation.RevokeInviteAsync(
                context.Session(), Id(request.InviteId, "invite_id"), context.CancellationToken)
        };
}
