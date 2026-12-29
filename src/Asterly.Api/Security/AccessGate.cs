using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Asterly.Api.Data;

namespace Asterly.Api.Security;

/// <summary>
/// Per-install access token (stored in the restricted folder next to the database) and single-use
/// login codes that the desktop host puts in the URL it opens, so the token never reaches browser history.
/// Browsers get a short-lived session id from <see cref="IssueSession"/> instead of the token itself, so
/// sign-out and <see cref="RotateToken"/> revoke what a copied cookie could replay (issue 586).
/// </summary>
public sealed class AccessGate
{
    public const string CookieName = "asterly_access";

    /// <summary>Cookie name before the rename (issue 433): still accepted, cleared on logout, never issued.</summary>
    public const string LegacyCookieName = "mafbot_access";
    private static readonly TimeSpan LoginCodeLifetime = TimeSpan.FromMinutes(2);

    /// <summary>Sessions live as long as the cookie that carries them: never longer, so a session cannot outlive the token it came from.</summary>
    internal static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);

    /// <summary>
    /// Ceiling on live sessions. Sweeping removes only expired ones, so a re-authentication loop could otherwise grow
    /// the store without bound over the 30-day lifetime; at this cap the whole table stays under ~200 KB.
    /// </summary>
    internal const int MaxLiveSessions = 1000;

    private readonly ConcurrentDictionary<string, DateTimeOffset> _loginCodes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SessionRecord> _sessions = new(StringComparer.Ordinal);
    private readonly object _rotationLock = new();
    private long _sessionEpoch;
    private volatile CurrentSecret _current;

    private sealed record CurrentSecret(string Token, byte[] Bytes);

    private readonly record struct SessionRecord(DateTimeOffset ExpiresAt, long Epoch, Guid? DeviceId);

    public AccessGate(string tokenPath)
    {
        TokenPath = tokenPath;
        var token = LoadOrCreateToken(tokenPath);
        _current = new CurrentSecret(token, Encoding.UTF8.GetBytes(token));
    }

    /// <summary>The token currently on disk. Reads take one snapshot, so a rotation cannot expose a mixed pair.</summary>
    public string Token => _current.Token;

    public string TokenPath { get; }

    public bool IsValid(string? candidate)
    {
        var current = _current;
        return !string.IsNullOrEmpty(candidate) &&
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(candidate), current.Bytes);
    }

    /// <summary>
    /// Issues a browser session id: random, never derived from the token, so it cannot be guessed from it.
    /// Expired sessions are dropped here, and the oldest live ones beyond <see cref="MaxLiveSessions"/> are evicted,
    /// so a re-authentication loop cannot grow the store and a legitimate sign-in always succeeds.
    /// </summary>
    public string IssueSession(Guid? deviceId = null)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (sessionId, record) in _sessions)
        {
            if (record.ExpiresAt <= now)
            {
                _sessions.TryRemove(sessionId, out _);
            }
        }

        var newSessionId = NewSecret();
        _sessions[newSessionId] = new SessionRecord(now.Add(SessionLifetime), Volatile.Read(ref _sessionEpoch), deviceId);

        var overflow = _sessions.Count - MaxLiveSessions;
        if (overflow > 0)
        {
            // Every session shares one lifetime, so the earliest expiry is the earliest issue. The session just added
            // is excluded by key, so a caller that hit the cap always keeps its own session.
            foreach (var sessionId in _sessions
                .Where(pair => !string.Equals(pair.Key, newSessionId, StringComparison.Ordinal))
                .OrderBy(pair => pair.Value.ExpiresAt)
                .Take(overflow)
                .Select(pair => pair.Key)
                .ToList())
            {
                _sessions.TryRemove(sessionId, out _);
            }
        }

        return newSessionId;
    }

    /// <summary>Live sessions, for the cap test. Expired entries are dropped at the next issue.</summary>
    internal int LiveSessionCount => _sessions.Count;

    public bool IsValidSession(string? candidate) =>
        !string.IsNullOrEmpty(candidate) &&
        _sessions.TryGetValue(candidate, out var record) &&
        record.Epoch == Volatile.Read(ref _sessionEpoch) &&
        record.ExpiresAt > DateTimeOffset.UtcNow;

    /// <summary>
    /// Validates a session and says which credential created it: null for the owner token, the device id for a device
    /// token (issue 1007). The caller must also check that the device is still active.
    /// </summary>
    public bool TryGetSession(string? candidate, out Guid? deviceId)
    {
        deviceId = null;
        if (string.IsNullOrEmpty(candidate) ||
            !_sessions.TryGetValue(candidate, out var record) ||
            record.Epoch != Volatile.Read(ref _sessionEpoch) ||
            record.ExpiresAt <= DateTimeOffset.UtcNow)
        {
            return false;
        }

        deviceId = record.DeviceId;
        return true;
    }

    /// <summary>Ends every browser session that a device token created; sessions of the owner and of other devices stay.</summary>
    public void RevokeSessionsOf(Guid deviceId)
    {
        foreach (var (sessionId, record) in _sessions)
        {
            if (record.DeviceId == deviceId)
            {
                _sessions.TryRemove(sessionId, out _);
            }
        }
    }

    /// <summary>Drops one session, so the cookie of the browser that signed out stops working everywhere it was copied.</summary>
    public void RevokeSession(string? candidate)
    {
        if (!string.IsNullOrEmpty(candidate))
        {
            _sessions.TryRemove(candidate, out _);
        }
    }

    /// <summary>
    /// Writes a new access token to the key file and revokes every browser session, so a copied token or cookie
    /// stops granting access (issue 586). Memory changes only after the file is on disk, so a failed write leaves
    /// the install exactly as it was. The session epoch is bumped before the map is cleared: a session issued
    /// during that window belongs to the old epoch and is refused anyway.
    /// </summary>
    public void RotateToken()
    {
        lock (_rotationLock)
        {
            var token = NewSecret();
            var temporary = TokenPath + ".new";
            File.WriteAllText(temporary, token);
            RestrictedDirectory.RestrictFile(temporary);
            if (File.Exists(TokenPath))
            {
                File.Replace(temporary, TokenPath, null);
            }
            else
            {
                File.Move(temporary, TokenPath);
            }

            _current = new CurrentSecret(token, Encoding.UTF8.GetBytes(token));
            Volatile.Write(ref _sessionEpoch, Volatile.Read(ref _sessionEpoch) + 1);
            _sessions.Clear();
        }
    }

    /// <summary>Issues a code valid once, for <see cref="LoginCodeLifetime"/>.</summary>
    public string IssueLoginCode()
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var (code, expiresAt) in _loginCodes)
        {
            if (expiresAt <= now)
            {
                _loginCodes.TryRemove(code, out _);
            }
        }

        var newCode = NewSecret();
        _loginCodes[newCode] = now.Add(LoginCodeLifetime);
        return newCode;
    }

    public bool TryRedeemLoginCode(string? code) =>
        !string.IsNullOrEmpty(code) &&
        _loginCodes.TryRemove(code, out var expiresAt) &&
        expiresAt > DateTimeOffset.UtcNow;

    private static string NewSecret() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    private static string LoadOrCreateToken(string path)
    {
        if (TryRead(path) is { } existing)
        {
            return existing;
        }

        var token = NewSecret();
        try
        {
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(token);
            }

            RestrictedDirectory.RestrictFile(path);
            return token;
        }
        catch (IOException)
        {
            // Another host is creating it (e.g. parallel hosts sharing a folder): wait for its content.
            for (var attempt = 0; attempt < 40; attempt++)
            {
                if (TryRead(path) is { } concurrent)
                {
                    return concurrent;
                }

                Thread.Sleep(25);
            }

            throw;
        }
    }

    private static string? TryRead(string path)
    {
        try
        {
            var value = File.Exists(path) ? File.ReadAllText(path).Trim() : null;
            return string.IsNullOrEmpty(value) ? null : value;
        }
        catch (IOException)
        {
            return null;
        }
    }
}
