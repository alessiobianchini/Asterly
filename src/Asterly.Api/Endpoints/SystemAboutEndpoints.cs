namespace Asterly.Api.Endpoints;

/// <summary>Product facts only: no paths, user, machine or settings values.</summary>
public sealed record AboutInfo(string Name, string Version, string? Commit, string License);

/// <summary>GET /api/system/about: product name, version, commit and licence for support and security reviews.</summary>
public static class SystemAbout
{
    public static void MapSystemAboutEndpoint(this WebApplication app) =>
        app.MapGet("/api/system/about", () => Results.Ok(Parse(Observability.VersionString)));

    /// <summary>Splits an informational version such as "1.17.54+&lt;sha&gt;"; a missing or empty suffix gives no commit.</summary>
    internal static AboutInfo Parse(string? informationalVersion)
    {
        var raw = informationalVersion?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return new AboutInfo("Asterly", "unknown", null, "MIT");
        }

        var plus = raw.IndexOf('+');
        var version = plus < 0 ? raw : raw[..plus];
        var commit = plus < 0 ? null : raw[(plus + 1)..];
        return new AboutInfo(
            "Asterly",
            string.IsNullOrEmpty(version) ? "unknown" : version,
            string.IsNullOrEmpty(commit) ? null : commit,
            "MIT");
    }
}
