using RaindropServer.Security;

namespace RaindropServer.Grpc;

/// <summary>
/// Which class of signed-in call each gRPC method is, for <see cref="AccountRateLimiter"/>. Method names
/// belong to the transport, so the table lives here; the allowances live in <see cref="RateLimitOptions"/>.
/// A method not listed is <see cref="RateLimitOptions.DefaultPolicy"/>.
/// </summary>
public static class RateLimitPolicies
{
    private static readonly Dictionary<string, string> Policies = new(StringComparer.Ordinal)
    {
        // Messages.
        ["/raindrop.v1.TextChannelService/SendMessage"] = RateLimitOptions.MessagesPolicy,
        ["/raindrop.v1.TextChannelService/SendEncryptedMessage"] = RateLimitOptions.MessagesPolicy,
        ["/raindrop.v1.TextChannelService/SendMessageUpdate"] = RateLimitOptions.MessagesPolicy,
        ["/raindrop.v1.TextChannelService/DeleteMessageUpdate"] = RateLimitOptions.MessagesPolicy,
        ["/raindrop.v1.TextChannelService/DeleteMessage"] = RateLimitOptions.MessagesPolicy,
        ["/raindrop.v1.TextChannelService/ReportMessage"] = RateLimitOptions.MessagesPolicy,
        ["/raindrop.v1.TextChannelService/PinMessage"] = RateLimitOptions.MessagesPolicy,
        ["/raindrop.v1.TextChannelService/UnpinMessage"] = RateLimitOptions.MessagesPolicy,

        // Uploads: a stream counts once however many frames it carries, so a resume costs one call.
        ["/raindrop.v1.AttachmentService/CreateUpload"] = RateLimitOptions.UploadsPolicy,
        ["/raindrop.v1.AttachmentService/Upload"] = RateLimitOptions.UploadsPolicy,

        // Changes to the server.
        ["/raindrop.v1.ChannelService/CreateChannel"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.ChannelService/RenameChannel"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.ChannelService/DeleteChannel"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.ChannelService/SetChannelTopic"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.ChannelService/ArrangeChannels"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.ChannelService/CreateCategory"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.ChannelService/RenameCategory"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.ChannelService/DeleteCategory"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.ChannelService/OpenDirect"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.ChannelService/BlockMember"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.ChannelService/UnblockMember"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.ChannelService/SetDisappearingMessages"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.RoleService/CreateRole"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.RoleService/UpdateRole"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.RoleService/DeleteRole"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.RoleService/AssignRole"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.RoleService/UnassignRole"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.TextChannelService/ResolveReport"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.MemberService/RemoveMember"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.MemberService/UnbanMember"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.MemberService/CreateInvite"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.MemberService/RevokeInvite"] = RateLimitOptions.ChangesPolicy,
        ["/raindrop.v1.MemberService/SetProfile"] = RateLimitOptions.ChangesPolicy,

        // Changes to the account.
        ["/raindrop.v1.UserService/ChangeUsername"] = RateLimitOptions.ChangesPolicy
    };

    /// <summary>The class <paramref name="method"/> (a full gRPC method name, as <c>ServerCallContext.Method</c> gives it) is in.</summary>
    public static string For(string method) =>
        Policies.GetValueOrDefault(method, RateLimitOptions.DefaultPolicy);
}
