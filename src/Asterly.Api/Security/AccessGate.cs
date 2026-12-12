using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Asterly.Api.Data;

namespace Asterly.Api.Security;

/// <summary>
/// Per-install access token (stored in the restricted folder next to the database) and single-use
/// login codes that the desktop host puts in the URL it opens, so the token never reaches browser history.
/// </summary>
public sealed class AccessGate
{
    public const string CookieName = "asterly_access";

    /// <summary>Cookie name before the rename (issue 433): still accepted, cleared on logout, never issued.</summary>
    public const string LegacyCookieName = "mafbot_access";
    private static readonly TimeSpan LoginCodeLifetime = TimeSpan.FromMinutes(2);

    private readonly ConcurrentDictionary<string, DateTimeOffset> _loginCodes = new(StringComparer.Ordinal);
    private readonly byte[] _tokenBytes;

    public AccessGate(string tokenPath)
    {
        TokenPath = tokenPath;
        Token = LoadOrCreateToken(tokenPath);
        _tokenBytes = Encoding.UTF8.GetBytes(Token);
    }

    public string Token { get; }

    public string TokenPath { get; }

    public bool IsValid(string? candidate) =>
        !string.IsNullOrEmpty(candidate) &&
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(candidate), _tokenBytes);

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
