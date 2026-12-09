using RaindropServer.Users;

namespace RaindropServer.Roles;

/// <summary>
/// Clears the roles an erased account left behind before its id becomes a member again (see
/// <see cref="RoleService.ClearForNewAccountAsync"/>). An admission policy, so it runs before the account
/// is written, and after the checks that come first; registered ahead of the moderation policy, so an
/// invite is never spent on an admission this refuses.
/// </summary>
public sealed class ErasedAccountRoles : IAdmissionPolicy
{
    private readonly RoleService _roles;

    public ErasedAccountRoles(RoleService roles) => _roles = roles;

    /// <inheritdoc />
    public Task AdmitAsync(AdmissionRequest request, CancellationToken cancellationToken) =>
        request.Kind == AdmissionKind.NewAccount
            ? _roles.ClearForNewAccountAsync(request.UserId, cancellationToken)
            : Task.CompletedTask;
}
