namespace RaindropServer.Users;

/// <summary>
/// Something holding data about a member that has to forget it when their account is erased: when they
/// leave asking for it, or when a preserved account's retention window closes. Called by
/// <see cref="UserService"/> and <see cref="RetentionCleanupService"/> after the account row is erased,
/// so <c>Users/</c> never learns what the other subsystems keep. A listener that throws is reported and
/// stepped over. Register with <c>TryAddEnumerable</c>.
/// </summary>
public interface IErasureListener
{
    /// <summary><paramref name="userId"/>'s account has just been erased.</summary>
    Task OnErasedAsync(Guid userId, CancellationToken cancellationToken);
}
