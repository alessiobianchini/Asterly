using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Asterly.Api.Data;
using Asterly.Api.Endpoints;
using Asterly.Api.Orchestration;

namespace Asterly.Api.Agents;

/// <summary>
/// The administrator's allowlist of LLM endpoint hosts (<c>Llm:AllowedEndpointHosts</c>, issue 1004). Modelled on
/// <see cref="Plugins.McpCommandPolicy"/>: the answer of the sources that hold against the user file is snapshotted
/// before that file is read and pinned after it, so the user-writable <c>appsettings.user.json</c> cannot widen it.
/// <para>
/// A host is compared as a parsed <see cref="Uri"/> host, never as a string: the host of
/// <c>https://allowed.example@evil.example/</c> is <c>evil.example</c>, so userinfo, ports, paths, a trailing dot,
/// upper case and IDN spellings all collapse to one canonical form before the comparison. An entry is a bare host
/// (<c>api.example.com</c>, an IPv4 literal, or a bracketed IPv6 literal) or <c>*.example.com</c>, which matches
/// subdomains only and never the bare domain. A scheme, port, path, userinfo or a bare <c>*</c> makes the entry
/// malformed, and one malformed entry makes the whole list deny everything: a typo must not read as an open policy.
/// </para>
/// </summary>
internal static class LlmEndpointPolicy
{
    internal const string AllowedHostsKey = "Llm:AllowedEndpointHosts";
    internal const string SnapshotKey = "Llm:InternalAllowedEndpointHostsSnapshot";
    internal const string AuditAction = "llm.endpoint_policy_denied";

    internal sealed record Decision(bool Allowed, string? Refusal)
    {
        internal static Decision Allow { get; } = new(true, null);
    }

    /// <summary>The configured list as JSON ("null" when no policy is configured), for the pinned snapshot.</summary>
    internal static string Capture(IConfiguration configuration) =>
        JsonSerializer.Serialize(ReadConfiguredList(configuration));

    /// <summary>Whether an administrator restricted the hosts at all, which is what makes the setting locked.</summary>
    internal static bool IsConfigured(IConfiguration configuration) => ResolveRaw(configuration) is not null;

    /// <summary>
    /// The hosts the policy allows, for display: null when no policy restricts anything, an empty list when it
    /// denies everything (an empty or malformed list).
    /// </summary>
    internal static IReadOnlyList<string>? ResolveAllowed(IConfiguration configuration)
    {
        var raw = ResolveRaw(configuration);
        return raw is null ? null : TryParseEntries(raw, out _) ? raw : [];
    }

    /// <summary>Whether a list the registry supplied is well formed (the machine-policy reader rejects the source if not).</summary>
    internal static bool TryNormalizeList(IReadOnlyList<string> entries, out string[] trimmed)
    {
        trimmed = entries.Select(entry => entry?.Trim() ?? string.Empty).ToArray();
        return TryParseEntries(trimmed, out _);
    }

    internal static Decision Evaluate(IConfiguration? configuration, string? baseUrl)
    {
        if (configuration is null)
        {
            return Decision.Allow;
        }

        var raw = ResolveRaw(configuration);
        if (raw is null)
        {
            return Decision.Allow;
        }

        if (!TryParseUrl(baseUrl, out var uri))
        {
            return new(false, $"The LLM endpoint address is not a valid http or https URL, so {AllowedHostsKey} cannot allow it.");
        }

        return EvaluateHost(raw, uri);
    }

    /// <summary>The same decision for a request about to leave the process, so a redirect hop is held to the same list.</summary>
    internal static Decision EvaluateUri(IConfiguration? configuration, Uri? target)
    {
        if (configuration is null)
        {
            return Decision.Allow;
        }

        var raw = ResolveRaw(configuration);
        if (raw is null)
        {
            return Decision.Allow;
        }

        if (target is null || !target.IsAbsoluteUri ||
            (target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps))
        {
            return new(false, $"The request address is not an http or https URL, so {AllowedHostsKey} cannot allow it.");
        }

        return EvaluateHost(raw, target);
    }

    /// <summary>The canonical host of an endpoint address (what the policy compares and the audit names), or null when it is not an http(s) URL.</summary>
    internal static string? HostOf(string? baseUrl) =>
        TryParseUrl(baseUrl, out var uri) ? Canonical(uri) : null;

    private static Decision EvaluateHost(string[] raw, Uri uri)
    {
        if (!TryParseEntries(raw, out var matchers))
        {
            return new(false, $"{AllowedHostsKey} is malformed, so no LLM endpoint host is allowed. " +
                              "Entries must be a host name, an IP address in brackets for IPv6, or *.domain, without scheme, port or path.");
        }

        var host = Canonical(uri);
        if (matchers.Any(matcher => matcher.Matches(host)))
        {
            return Decision.Allow;
        }

        var shown = raw.Length == 0 ? "none" : string.Join(", ", raw);
        // The host shown is the parsed one, never the raw text: userinfo in the URL may carry a credential.
        return new(false, $"LLM endpoint host '{host}' is not allowed by {AllowedHostsKey}. Allowed hosts: {shown}.");
    }

    private static bool TryParseUrl(string? value, out Uri uri)
    {
        uri = null!;
        if (string.IsNullOrWhiteSpace(value) ||
            !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var parsed) ||
            (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    /// <summary>The pinned snapshot when startup wrote one, the live configured list otherwise. Null means no restriction.</summary>
    private static string[]? ResolveRaw(IConfiguration configuration)
    {
        if (configuration[SnapshotKey] is { } snapshot)
        {
            try
            {
                return JsonSerializer.Deserialize<string[]>(snapshot);
            }
            catch (JsonException)
            {
                // A snapshot nobody can read is not "no policy": deny everything.
                return [];
            }
        }

        return ReadConfiguredList(configuration);
    }

    private static string[]? ReadConfiguredList(IConfiguration configuration)
    {
        var section = configuration.GetSection(AllowedHostsKey);
        var children = section.GetChildren().ToArray();
        var mentioned = children.Length > 0 || configuration.AsEnumerable().Any(
            pair => pair.Key.Equals(AllowedHostsKey, StringComparison.OrdinalIgnoreCase));
        if (!mentioned)
        {
            return null;
        }

        // A scalar, a child that is not an index, a blank entry or a nested object is a malformed list, and a
        // malformed list denies everything rather than reading as "no policy".
        if (!string.IsNullOrEmpty(section.Value) || children.Any(child =>
            !int.TryParse(child.Key, CultureInfo.InvariantCulture, out var index) || index < 0 ||
            string.IsNullOrWhiteSpace(child.Value) || child.GetChildren().Any()))
        {
            return [];
        }

        return children.Select(child => child.Value!.Trim()).ToArray();
    }

    private static bool TryParseEntries(IReadOnlyList<string> raw, out List<Matcher> matchers)
    {
        matchers = [];
        foreach (var entry in raw)
        {
            if (!TryParseEntry(entry, out var matcher))
            {
                matchers = [];
                return false;
            }

            matchers.Add(matcher);
        }

        return true;
    }

    private static bool TryParseEntry(string entry, out Matcher matcher)
    {
        matcher = default;
        var text = entry.Trim();
        var wildcard = text.StartsWith("*.", StringComparison.Ordinal);
        var hostText = wildcard ? text[2..] : text;
        if (hostText.Length == 0 || hostText.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) ||
                c is '*' or '/' or '\\' or '@' or '?' or '#' or '%' or '"' or '\'' or ','))
        {
            return false;
        }

        // ':' is only legal inside the brackets of an IPv6 literal; anywhere else it is a scheme or a port.
        var bracketed = hostText.Length > 2 && hostText[0] == '[' && hostText[^1] == ']';
        if ((hostText.Contains(':') && !bracketed) || (!bracketed && (hostText.Contains('[') || hostText.Contains(']'))))
        {
            return false;
        }

        if (hostText.StartsWith('.') || hostText.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        if (!Uri.TryCreate($"http://{hostText}/", UriKind.Absolute, out var parsed) ||
            !string.IsNullOrEmpty(parsed.UserInfo) || parsed.AbsolutePath != "/" || !parsed.IsDefaultPort ||
            parsed.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
        {
            return false;
        }

        var canonical = Canonical(parsed);
        if (wildcard)
        {
            // "*.127.0.0.1" and "*.[::1]" make no sense, and a wildcard must name a domain.
            if (parsed.HostNameType != UriHostNameType.Dns || bracketed ||
                !hostText.Any(char.IsLetter) || canonical.Length == 0)
            {
                return false;
            }

            matcher = new Matcher(canonical, true);
            return true;
        }

        matcher = new Matcher(canonical, false);
        return true;
    }

    /// <summary>
    /// One spelling per host: IDN labels as punycode, lower case, no trailing root dot, IPv4-mapped IPv6 as the IPv4
    /// it reaches, IPv6 without brackets or zone. Taken from <see cref="Uri"/> so it is the host the connection uses.
    /// </summary>
    private static string Canonical(Uri uri)
    {
        if (uri.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 ||
            IPAddress.TryParse(uri.Host.Trim('[', ']'), out _))
        {
            if (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address))
            {
                if (address.IsIPv4MappedToIPv6)
                {
                    address = address.MapToIPv4();
                }

                if (address.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    address = new IPAddress(address.GetAddressBytes());
                }

                return address.ToString().ToLowerInvariant();
            }
        }

        var host = uri.IdnHost.ToLowerInvariant();
        return host.EndsWith('.') ? host[..^1] : host;
    }

    private readonly record struct Matcher(string Host, bool Wildcard)
    {
        internal bool Matches(string candidate) =>
            Wildcard
                ? candidate.Length > Host.Length + 1 && candidate.EndsWith("." + Host, StringComparison.Ordinal) &&
                  !IPAddress.TryParse(candidate, out _)
                : string.Equals(candidate, Host, StringComparison.Ordinal);
    }

    /// <summary>
    /// The save-time gate shared by every endpoint that stores an LLM address: null when the address is allowed,
    /// otherwise the refusal is audited (<see cref="AuditAction"/>) and the 400 the caller returns as is.
    /// </summary>
    internal static async Task<IResult?> RefuseAsync(
        AsterlyDbContext db, IConfiguration configuration, string? baseUrl, string? subject, HttpContext httpContext, CancellationToken ct)
    {
        var decision = Evaluate(configuration, baseUrl);
        if (decision.Allowed)
        {
            return null;
        }

        var refusal = decision.Refusal ?? "The LLM endpoint host is not allowed.";
        await RecordDenialAsync(db, baseUrl, subject, refusal, httpContext.Connection.RemoteIpAddress?.ToString(), ct);
        return Results.BadRequest(new { error = refusal });
    }

    /// <summary>
    /// Writes one audit row for a refused endpoint. The address is reduced the way every other configuration audit
    /// reduces it (no userinfo, no query), because the refused value is exactly the shape a credential hides in.
    /// </summary>
    internal static async Task RecordDenialAsync(
        AsterlyDbContext db, string? refusedBaseUrl, string? subject, string refusal, string? clientIp, CancellationToken ct)
    {
        var detail = string.IsNullOrWhiteSpace(subject) ? refusal : $"{refusal} Subject: {subject}.";
        db.AuditEntries.Add(AuditLog.Create(
            AuditAction, null, null, ConfigAudit.DescribeAddress(refusedBaseUrl).Trim('"'), "denied", detail, clientIp: clientIp));
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>
/// Raised instead of sending a request the allowlist forbids. It is an <see cref="HttpRequestException"/> so the
/// probes that already treat a failed request as "unreachable" keep working, and its message is the readable refusal.
/// </summary>
internal sealed class LlmEndpointPolicyException(string message) : HttpRequestException(message);

/// <summary>
/// Audits call-time refusals (a row saved before the policy existed, a bot run, a compaction) without flooding the
/// log: the same host is recorded once per <see cref="Window"/>, however many runs hit it.
/// </summary>
public sealed class LlmEndpointDenialAuditor(IServiceScopeFactory scopes, TimeProvider? time = null)
{
    internal static readonly TimeSpan Window = TimeSpan.FromMinutes(15);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _last = new(StringComparer.Ordinal);

    internal void Record(string? baseUrl, string? subject, string refusal)
    {
        var key = LlmEndpointPolicy.HostOf(baseUrl) ?? "(invalid)";
        var now = _time.GetUtcNow();
        var due = false;
        _last.AddOrUpdate(
            key,
            _ =>
            {
                due = true;
                return now;
            },
            (_, previous) =>
            {
                if (now - previous < Window)
                {
                    return previous;
                }

                due = true;
                return now;
            });
        if (!due)
        {
            return;
        }

        try
        {
            using var scope = scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AsterlyDbContext>();
            LlmEndpointPolicy.RecordDenialAsync(db, baseUrl, subject, refusal, null, CancellationToken.None)
                .GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // The refusal itself is what protects; a failed audit write must not turn it into a different error.
        }
    }
}

/// <summary>Holds every request of the LLM clients to the allowlist, whichever hop it is, so a redirect cannot leave it.</summary>
internal sealed class LlmEndpointPolicyHandler(IConfiguration configuration, LlmEndpointDenialAuditor? auditor = null) : DelegatingHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var decision = LlmEndpointPolicy.EvaluateUri(configuration, request.RequestUri);
        if (!decision.Allowed)
        {
            var refusal = decision.Refusal ?? "The LLM endpoint host is not allowed.";
            // A redirect hop or a replayed request is refused here, not by the factory, so it is audited here too.
            auditor?.Record(request.RequestUri?.OriginalString, "request", refusal);
            throw new LlmEndpointPolicyException(refusal);
        }

        return base.SendAsync(request, cancellationToken);
    }
}
