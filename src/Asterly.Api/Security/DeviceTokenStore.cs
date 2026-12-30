using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Asterly.Api.Data;
using Asterly.Api.Plugins;
using Microsoft.EntityFrameworkCore;

namespace Asterly.Api.Security;

public enum DeviceAuthStatus
{
    /// <summary>The candidate is not shaped like a device token: the caller falls through to its other credentials.</summary>
    NotADeviceToken,
    Valid,
    Expired,
    Revoked
}

public readonly record struct DeviceAuthResult(DeviceAuthStatus Status, Guid Id = default, string Label = "", DateTimeOffset? ExpiresAt = null);

public sealed record DeviceTokenInfo(Guid Id, string Label, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt, DateTimeOffset? ExpiresAt, DateTimeOffset? RevokedAt, string Status);

public sealed record CreatedDeviceToken(DeviceTokenInfo Info, string Token);

/// <summary>A label or expiry the store refuses. <see cref="IsConflict"/> marks a duplicate label or a full table.</summary>
public sealed class DeviceTokenException(string message, bool isConflict = false) : Exception(message)
{
    public bool IsConflict { get; } = isConflict;
}

public enum RevokeResult { Revoked, AlreadyRevoked, NotFound }

/// <summary>
/// Per-device access tokens (issue 1007, decision 0024). The active set lives in memory and is loaded once at startup,
/// so validating a request never touches the database: a database failure can only deny a device token, never admit
/// one, and the owner token (which is a file, see <see cref="AccessGate"/>) is unaffected. Only the SHA-256 of a token
/// is stored; the token is 256 random bits, so a fast hash is enough and a lookup compares every active hash in
/// constant time.
/// <para>
/// Revoking removes the token from memory first (the bearer fails at once), then ends its sessions and in-flight
/// requests, then writes <c>RevokedAt</c>. If that write fails the token stays denied until restart and the caller is
/// told, so the operator can retry: a restart never resurrects a token whose revocation was recorded.
/// </para>
/// </summary>
public sealed class DeviceTokenStore(
    IServiceScopeFactory scopes,
    AccessGate gate,
    TimeProvider time,
    ILogger<DeviceTokenStore> logger)
{
    /// <summary>Recognizable prefix, so a secret scanner and <see cref="SecretRedactor"/> can find a leaked token.</summary>
    public const string Prefix = "asterly_dt_";

    public const int MaxLabelLength = 64;
    public const int MaxActiveTokens = 100;
    public static readonly TimeSpan MinLifetime = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(3650);

    private static readonly TimeSpan LastUsedPersistInterval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan RejectionAuditInterval = TimeSpan.FromMinutes(1);
    private const string AllowedPunctuation = "-_.,:;()'/#+&@!";

    private sealed class Entry(Guid id, string label, byte[] hash, DateTimeOffset createdAt, DateTimeOffset? expiresAt)
    {
        public Guid Id { get; } = id;
        public string Label { get; } = label;
        public byte[] Hash { get; } = hash;
        public DateTimeOffset CreatedAt { get; } = createdAt;
        public DateTimeOffset? ExpiresAt { get; } = expiresAt;
        public long LastUsedTicks;
        public long LastPersistedTicks;
    }

    private sealed record RevokedEntry(Guid Id, string Label, byte[] Hash);

    private readonly SemaphoreSlim _mutation = new(1, 1);
    private readonly ConcurrentDictionary<(Guid Id, string Action), long> _lastRejectionAudit = new();
    private readonly ConcurrentDictionary<Guid, ConcurrentDictionary<CancellationTokenSource, byte>> _requests = new();
    private volatile Entry[] _active = [];
    private volatile RevokedEntry[] _revoked = [];
    private volatile bool _loaded;

    /// <summary>
    /// Reads the table once. A failure leaves the store empty (every device token is refused) and is retried by the next
    /// owner action that needs the table; it never throws, so a damaged database cannot stop the host or the owner.
    /// </summary>
    public async Task<bool> LoadAsync(CancellationToken ct)
    {
        await _mutation.WaitAsync(ct);
        try
        {
            return await LoadCoreAsync(ct);
        }
        finally
        {
            _mutation.Release();
        }
    }

    private async Task<bool> LoadCoreAsync(CancellationToken ct)
    {
        if (_loaded)
        {
            return true;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            var rows = await db.AccessTokens.AsNoTracking().ToListAsync(ct);
            var active = new List<Entry>();
            var revoked = new List<RevokedEntry>();
            foreach (var row in rows)
            {
                byte[] hash;
                try
                {
                    hash = Convert.FromHexString(row.TokenHash);
                }
                catch (FormatException)
                {
                    continue;
                }

                if (hash.Length != SHA256.HashSizeInBytes)
                {
                    continue;
                }

                if (row.RevokedAt is not null)
                {
                    revoked.Add(new RevokedEntry(row.Id, row.Label, hash));
                    continue;
                }

                var entry = new Entry(row.Id, row.Label, hash, row.CreatedAt, row.ExpiresAt);
                if (row.LastUsedAt is { } lastUsed)
                {
                    entry.LastUsedTicks = lastUsed.UtcTicks;
                    entry.LastPersistedTicks = lastUsed.UtcTicks;
                }

                active.Add(entry);
            }

            _active = [.. active];
            _revoked = [.. revoked];
            _loaded = true;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The device token table could not be read; device tokens are refused until it can.");
            return false;
        }
    }

    /// <summary>Checks a bearer value against the active and revoked tokens. Never touches the database.</summary>
    public DeviceAuthResult Authenticate(string? candidate)
    {
        if (string.IsNullOrEmpty(candidate) || !candidate.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return new DeviceAuthResult(DeviceAuthStatus.NotADeviceToken);
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(candidate));
        Entry? match = null;
        foreach (var entry in _active)
        {
            // No early exit: the loop takes the same time wherever the match is.
            if (CryptographicOperations.FixedTimeEquals(hash, entry.Hash))
            {
                match = entry;
            }
        }

        if (match is not null)
        {
            var now = time.GetUtcNow();
            if (match.ExpiresAt is { } expiresAt && expiresAt <= now)
            {
                return new DeviceAuthResult(DeviceAuthStatus.Expired, match.Id, match.Label, match.ExpiresAt);
            }

            Touch(match, now);
            return new DeviceAuthResult(DeviceAuthStatus.Valid, match.Id, match.Label, match.ExpiresAt);
        }

        RevokedEntry? gone = null;
        foreach (var entry in _revoked)
        {
            if (CryptographicOperations.FixedTimeEquals(hash, entry.Hash))
            {
                gone = entry;
            }
        }

        return gone is null
            ? new DeviceAuthResult(DeviceAuthStatus.NotADeviceToken)
            : new DeviceAuthResult(DeviceAuthStatus.Revoked, gone.Id, gone.Label);
    }

    /// <summary>True while the token exists, is not revoked and has not expired. Sessions and streams re-check this.</summary>
    public bool TryGetActive(Guid id, out string label, out DateTimeOffset? expiresAt)
    {
        var now = time.GetUtcNow();
        foreach (var entry in _active)
        {
            if (entry.Id == id)
            {
                label = entry.Label;
                expiresAt = entry.ExpiresAt;
                if (entry.ExpiresAt is { } expiry && expiry <= now)
                {
                    return false;
                }

                Touch(entry, now);
                return true;
            }
        }

        label = string.Empty;
        expiresAt = null;
        return false;
    }

    /// <summary>
    /// True at most once per minute per token and audit action, so a client retrying a refused call in a loop writes one
    /// audit entry a minute instead of one per request, and one kind of refusal never hides another.
    /// </summary>
    public bool ShouldAuditRejection(Guid id, string action)
    {
        var now = time.GetUtcNow().UtcTicks;
        var due = now - RejectionAuditInterval.Ticks;
        var allowed = false;
        _lastRejectionAudit.AddOrUpdate(
            (id, action),
            _ => { allowed = true; return now; },
            (_, last) =>
            {
                allowed = last <= due;
                return allowed ? now : last;
            });
        return allowed;
    }

    private void Touch(Entry entry, DateTimeOffset now)
    {
        Interlocked.Exchange(ref entry.LastUsedTicks, now.UtcTicks);
        var persisted = Interlocked.Read(ref entry.LastPersistedTicks);
        if (now.UtcTicks - persisted < LastUsedPersistInterval.Ticks ||
            Interlocked.CompareExchange(ref entry.LastPersistedTicks, now.UtcTicks, persisted) != persisted)
        {
            return;
        }

        _ = PersistLastUsedAsync(entry.Id, now);
    }

    private async Task PersistLastUsedAsync(Guid id, DateTimeOffset at)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            var row = await db.AccessTokens.FirstOrDefaultAsync(t => t.Id == id);
            if (row is { RevokedAt: null })
            {
                row.LastUsedAt = at;
                await db.SaveChangesAsync();
            }
        }
        catch (Exception ex)
        {
            // Best effort: 'last used' is informational and must never fail a request.
            logger.LogDebug(ex, "Could not record the last use of a device token.");
        }
    }

    /// <summary>
    /// Registers a request made with a device credential. Its token is cancelled when the device is revoked or expires,
    /// which ends a stream (SSE) that was opened with it. Dispose when the request ends.
    /// </summary>
    public TrackedRequest Track(Guid deviceId, DateTimeOffset? expiresAt, CancellationToken requestAborted)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        var bucket = _requests.GetOrAdd(deviceId, _ => new ConcurrentDictionary<CancellationTokenSource, byte>());
        bucket[source] = 0;
        if (expiresAt is { } expiry)
        {
            var remaining = expiry - time.GetUtcNow();
            if (remaining <= TimeSpan.Zero)
            {
                source.Cancel();
            }
            else if (remaining < TimeSpan.FromDays(24))
            {
                source.CancelAfter(remaining);
            }
        }

        // Revocation can land between authentication and registration: look again once registered.
        if (!TryGetActive(deviceId, out _, out _))
        {
            source.Cancel();
        }

        return new TrackedRequest(this, deviceId, source);
    }

    public sealed class TrackedRequest(DeviceTokenStore owner, Guid deviceId, CancellationTokenSource source) : IDisposable
    {
        public CancellationToken Token => source.Token;

        public void Dispose()
        {
            if (owner._requests.TryGetValue(deviceId, out var bucket))
            {
                bucket.TryRemove(source, out _);
            }

            source.Dispose();
        }
    }

    private void DenyInMemory(AccessToken row)
    {
        if (_revoked.Any(r => r.Id == row.Id))
        {
            return;
        }

        try
        {
            _revoked = [.. _revoked, new RevokedEntry(row.Id, row.Label, Convert.FromHexString(row.TokenHash))];
        }
        catch (FormatException)
        {
        }

        gate.RevokeSessionsOf(row.Id);
        CancelRequests(row.Id);
    }

    private void CancelRequests(Guid deviceId)
    {
        if (_requests.TryGetValue(deviceId, out var bucket))
        {
            foreach (var source in bucket.Keys)
            {
                try
                {
                    source.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    /// <summary>Returns the normalized label, or throws <see cref="DeviceTokenException"/>.</summary>
    public static string ValidateLabel(string? label)
    {
        var trimmed = label?.Trim() ?? string.Empty;
        if (trimmed.Length is 0 or > MaxLabelLength)
        {
            throw new DeviceTokenException($"The label must be 1 to {MaxLabelLength} characters.");
        }

        if (trimmed.Contains(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new DeviceTokenException("The label must not look like an access token.");
        }

        foreach (var rune in trimmed.EnumerateRunes())
        {
            var category = Rune.GetUnicodeCategory(rune);
            var allowed = category is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter
                or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter
                or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark
                || rune.Value == ' '
                || (rune.IsAscii && AllowedPunctuation.Contains((char)rune.Value, StringComparison.Ordinal));
            if (!allowed)
            {
                throw new DeviceTokenException(
                    "The label may contain letters, digits, spaces and these characters only: " + AllowedPunctuation);
            }
        }

        return trimmed;
    }

    private static string Key(string label) => label.Normalize(NormalizationForm.FormKC).ToUpperInvariant();

    /// <summary>Creates a token. The returned token is the only copy: the table keeps its hash.</summary>
    public async Task<CreatedDeviceToken> CreateAsync(string? label, DateTimeOffset? expiresAt, CancellationToken ct)
    {
        var normalized = ValidateLabel(label);
        var now = time.GetUtcNow();
        if (expiresAt is { } requested)
        {
            if (requested < now.Add(MinLifetime) || requested > now.Add(MaxLifetime))
            {
                throw new DeviceTokenException("The expiry must be at least a minute and at most ten years from now.");
            }

            expiresAt = requested.ToUniversalTime();
        }

        await _mutation.WaitAsync(ct);
        try
        {
            if (!await LoadCoreAsync(ct))
            {
                throw new InvalidOperationException("The device token table is unavailable.");
            }

            // An expired token is not active: it neither counts toward the cap nor keeps its label.
            var live = _active.Where(e => e.ExpiresAt is not { } expiry || expiry > now).ToArray();
            if (live.Length >= MaxActiveTokens)
            {
                throw new DeviceTokenException($"At most {MaxActiveTokens} device tokens can be active. Revoke one first.", isConflict: true);
            }

            var key = Key(normalized);
            if (live.Any(e => Key(e.Label) == key))
            {
                throw new DeviceTokenException("A device token with this label is already active.", isConflict: true);
            }

            var token = Prefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            var row = new AccessToken
            {
                Id = Guid.NewGuid(),
                Label = normalized,
                TokenHash = Convert.ToHexStringLower(hash),
                CreatedAt = now,
                ExpiresAt = expiresAt
            };

            await using (var scope = scopes.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
                db.AccessTokens.Add(row);
                await db.SaveChangesAsync(ct);
            }

            _active = [.. _active, new Entry(row.Id, row.Label, hash, row.CreatedAt, row.ExpiresAt)];
            // Any other place the token could surface (a log line, a tool result) is masked by value too.
            SecretRedactor.RegisterKnownSecret(token);
            return new CreatedDeviceToken(ToInfo(row, null), token);
        }
        finally
        {
            _mutation.Release();
        }
    }

    /// <summary>
    /// Revokes one token: denied in memory first, sessions and streams ended, then recorded. Throws if the record cannot
    /// be written; the token stays denied and the call can be repeated.
    /// </summary>
    public async Task<RevokeResult> RevokeAsync(Guid id, CancellationToken ct)
    {
        await _mutation.WaitAsync(ct);
        try
        {
            // Denied in memory first, whatever the record says: the bearer fails at once.
            var entry = _active.FirstOrDefault(e => e.Id == id);
            if (entry is not null)
            {
                _active = [.. _active.Where(e => e.Id != id)];
                _revoked = [.. _revoked, new RevokedEntry(entry.Id, entry.Label, entry.Hash)];
                gate.RevokeSessionsOf(id);
                CancelRequests(id);
            }
            else if (!await LoadCoreAsync(ct))
            {
                throw new InvalidOperationException("The device token table is unavailable.");
            }

            // The row decides, not the memory: a revocation whose write failed earlier leaves a row without RevokedAt,
            // and a retry must persist it or a restart would load the token as active again.
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            var row = await db.AccessTokens.FirstOrDefaultAsync(t => t.Id == id, CancellationToken.None);
            if (row is null)
            {
                return entry is null ? RevokeResult.NotFound : RevokeResult.Revoked;
            }

            if (row.RevokedAt is not null)
            {
                return RevokeResult.AlreadyRevoked;
            }

            if (entry is null)
            {
                DenyInMemory(row);
            }

            row.RevokedAt = time.GetUtcNow();
            await db.SaveChangesAsync(CancellationToken.None);
            return RevokeResult.Revoked;
        }
        finally
        {
            _mutation.Release();
        }
    }

    /// <summary>
    /// Revokes every device token (owner token rotation keeps its meaning: every bearer and session stops). Same order
    /// as <see cref="RevokeAsync"/>; the in-memory denial happens even when recording it fails.
    /// </summary>
    public async Task RevokeAllAsync(CancellationToken ct)
    {
        await _mutation.WaitAsync(ct);
        try
        {
            var entries = _active;
            _active = [];
            _revoked = [.. _revoked, .. entries.Select(e => new RevokedEntry(e.Id, e.Label, e.Hash))];
            foreach (var entry in entries)
            {
                gate.RevokeSessionsOf(entry.Id);
                CancelRequests(entry.Id);
            }

            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            var open = await db.AccessTokens.Where(t => t.RevokedAt == null).ToListAsync(CancellationToken.None);
            var now = time.GetUtcNow();
            foreach (var row in open)
            {
                row.RevokedAt = now;
            }

            if (open.Count > 0)
            {
                await db.SaveChangesAsync(CancellationToken.None);
            }
        }
        finally
        {
            _mutation.Release();
        }
    }

    public async Task<IReadOnlyList<DeviceTokenInfo>> ListAsync(CancellationToken ct)
    {
        // Under the mutation lock, so a token being created (row written, memory not yet updated) is not mistaken for a
        // pending revocation.
        await _mutation.WaitAsync(ct);
        try
        {
            return await ListCoreAsync(ct);
        }
        finally
        {
            _mutation.Release();
        }
    }

    private async Task<IReadOnlyList<DeviceTokenInfo>> ListCoreAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
        var rows = await db.AccessTokens.ToListAsync(ct);
        var live = _active.ToDictionary(e => e.Id);

        // A row without RevokedAt that memory no longer holds is a revocation whose write failed: refuse it in the list
        // and try to record it now, so the next restart cannot bring it back.
        var pending = _loaded ? rows.Where(r => r.RevokedAt is null && !live.ContainsKey(r.Id)).ToList() : [];
        if (pending.Count > 0)
        {
            try
            {
                foreach (var row in pending)
                {
                    DenyInMemory(row);
                    row.RevokedAt = time.GetUtcNow();
                }

                await db.SaveChangesAsync(CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "A pending device token revocation could not be recorded.");
            }
        }

        return [.. rows
            .OrderByDescending(r => r.CreatedAt)
            .Select(r => ToInfo(r, live.TryGetValue(r.Id, out var entry) && entry.LastUsedTicks != 0
                ? new DateTimeOffset(entry.LastUsedTicks, TimeSpan.Zero) : null))];
    }

    private DeviceTokenInfo ToInfo(AccessToken row, DateTimeOffset? liveLastUsed)
    {
        var status = row.RevokedAt is not null || (_loaded && _active.All(e => e.Id != row.Id)) ? "revoked"
            : row.ExpiresAt is { } expiry && expiry <= time.GetUtcNow() ? "expired"
            : "active";
        var lastUsed = liveLastUsed is { } live && (row.LastUsedAt is null || live > row.LastUsedAt) ? live : row.LastUsedAt;
        return new DeviceTokenInfo(row.Id, row.Label, row.CreatedAt, lastUsed, row.ExpiresAt, row.RevokedAt, status);
    }
}
