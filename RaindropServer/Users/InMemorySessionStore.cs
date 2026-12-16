using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace RaindropServer.Users;

/// <summary>
/// The default <see cref="ISessionStore"/>: a concurrent dictionary of tokens, swept lazily.
/// Sessions are intentionally lost on restart — see <see cref="UserSession"/>.
/// </summary>
public sealed class InMemorySessionStore : ISessionStore
{
    private const int TokenBytes = 32;

    private readonly ConcurrentDictionary<string, UserSession> _sessions = new(StringComparer.Ordinal);
    private readonly UserOptions _options;
    private readonly TimeProvider _time;

    public InMemorySessionStore(UserOptions options, TimeProvider? time = null)
    {
        _options = options;
        _time = time ?? TimeProvider.System;
    }

    public UserSession Create(Guid userId, string username)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var session = new UserSession(
            Token: Base64Url(RandomNumberGenerator.GetBytes(TokenBytes)),
            UserId: userId,
            Username: username,
            CreatedAtUtc: now,
            ExpiresAtUtc: now + _options.SessionIdleTimeout);

        _sessions[session.Token] = session;
        return session;
    }

    public bool TryValidate(string token, out UserSession session)
    {
        session = null!;

        if (string.IsNullOrEmpty(token))
            return false;

        // Compare-and-swap: the renewed session replaces the one we read only if nothing changed it
        // meanwhile, so a removal between the read and the write is never undone.
        while (_sessions.TryGetValue(token, out var found))
        {
            var now = _time.GetUtcNow().UtcDateTime;

            if (found.ExpiresAtUtc <= now)
            {
                if (_sessions.TryRemove(new KeyValuePair<string, UserSession>(token, found)))
                    return false;
                continue;
            }

            // Slide the idle timeout forward on every authenticated request.
            var renewed = found with { ExpiresAtUtc = now + _options.SessionIdleTimeout };
            if (_sessions.TryUpdate(token, renewed, found))
            {
                session = renewed;
                return true;
            }
        }

        return false;
    }

    public bool IsActive(string token) =>
        !string.IsNullOrEmpty(token)
        && _sessions.TryGetValue(token, out var session)
        && session.ExpiresAtUtc > _time.GetUtcNow().UtcDateTime;

    public void Remove(string token) => _sessions.TryRemove(token, out _);

    public void RemoveAllForUser(Guid userId)
    {
        foreach (var (token, session) in _sessions)
        {
            if (session.UserId == userId)
                _sessions.TryRemove(token, out _);
        }
    }

    public bool BindDevice(string token, Guid deviceId)
    {
        while (_sessions.TryGetValue(token, out var session))
        {
            if (session.ExpiresAtUtc <= _time.GetUtcNow().UtcDateTime)
                return false;

            if (_sessions.TryUpdate(token, session with { DeviceId = deviceId }, session))
                return true;
        }

        return false;
    }

    public void RemoveAllForDevice(Guid userId, Guid deviceId)
    {
        foreach (var (token, session) in _sessions)
        {
            if (session.UserId == userId && session.DeviceId == deviceId)
                _sessions.TryRemove(token, out _);
        }
    }

    public void RenameUser(Guid userId, string username)
    {
        foreach (var token in _sessions.Keys)
        {
            // Retry while another write (a validation's slide, say) gets in first, so the rename is not lost.
            while (_sessions.TryGetValue(token, out var session) && session.UserId == userId)
            {
                if (_sessions.TryUpdate(token, session with { Username = username }, session))
                    break;
            }
        }
    }

    public int Count
    {
        get
        {
            var now = _time.GetUtcNow().UtcDateTime;
            return _sessions.Values.Count(session => session.ExpiresAtUtc > now);
        }
    }

    public int RemoveExpired()
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var removed = 0;

        foreach (var (token, session) in _sessions)
        {
            if (session.ExpiresAtUtc <= now && _sessions.TryRemove(token, out _))
                removed++;
        }

        return removed;
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
