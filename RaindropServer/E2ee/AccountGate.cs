namespace RaindropServer.E2ee;

/// <summary>
/// Lets one change to an account's identity happen at a time: signing a device in, replacing the
/// identity, and writing what guards it. Without it, a stolen device's request that passed its checks
/// a moment before the identity was replaced would still be written a moment after, and put that
/// device, or its authenticator, back on the account.
/// </summary>
/// <remarks>Accounts share a fixed number of locks, so an anonymous caller cannot make it grow.</remarks>
public sealed class AccountGate
{
    private readonly SemaphoreSlim[] _locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>Runs <paramref name="work"/> with nothing else changing the account. Do not nest.</summary>
    public async Task<T> RunAsync<T>(Guid userId, Func<Task<T>> work, CancellationToken cancellationToken)
    {
        var gate = _locks[(uint)userId.GetHashCode() % (uint)_locks.Length];
        await gate.WaitAsync(cancellationToken);
        try
        {
            return await work();
        }
        finally
        {
            gate.Release();
        }
    }
}
