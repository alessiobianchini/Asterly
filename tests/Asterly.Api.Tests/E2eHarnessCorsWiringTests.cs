using System.Text.RegularExpressions;

namespace Asterly.Api.Tests;

/// <summary>
/// #894: the e2e harness serves the browser from a random 127.0.0.1 port (<c>flows.spec.ts:82</c>) and starts the API
/// in Development, so the only thing that lets that origin through the CORS policy is the
/// <c>Cors__AllowedOrigins__0</c> injection at <c>flows.spec.ts:90</c>. While the policy still accepted any loopback
/// origin that line was redundant; #892/#893 removed the wildcard, which made it load-bearing without adding a test.
/// Deleting or renaming it now cannot fail a browser request (the web app proxies /api, so nothing is cross-origin) -
/// the suite would keep passing while the API silently answered only one origin, and the next person to widen the
/// harness would chase a Playwright flake. This pins the wiring that no runtime assertion can observe.
/// </summary>
public class E2eHarnessCorsWiringTests
{
    private static string HarnessFile =>
        RepoFile("src", "asterly-web", "e2e", "flows.spec.ts");

    /// <summary>Walks up from the test binaries to the folder holding Asterly.sln, so a stray file cannot pin a foreign tree.</summary>
    private static string RepoFile(params string[] parts)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Asterly.sln")))
        {
            dir = dir.Parent;
        }

        return Path.Combine([dir?.FullName ?? throw new FileNotFoundException("Asterly.sln was not found above the test binaries."), .. parts]);
    }

    [Fact]
    public void HarnessInjectsTheBrowserOriginIntoTheApiCorsAllowlist()
    {
        Assert.True(File.Exists(HarnessFile), $"{HarnessFile} no longer exists; update this guard with the harness.");

        var source = File.ReadAllText(HarnessFile);

        // The configuration key is the double-underscore form; a typo here (single underscore, wrong section name)
        // is invisible at runtime because the value simply never binds and the default list is used instead.
        var injection = Regex.Match(source, @"Cors__AllowedOrigins__0:\s*(?<value>[^,\r\n]+)");
        Assert.True(injection.Success,
            $"{HarnessFile} no longer injects Cors__AllowedOrigins__0. The API policy names exact origins only " +
            "(#892), so the harness stops being allowed to call it and the e2e suite passes for the wrong reason.");

        // It must track the browser's own randomly assigned port, not a literal: the harness picks a free port per run.
        Assert.Equal("webUrl", injection.Groups["value"].Value.Trim());
    }

    [Fact]
    public void HarnessStillRunsTheApiInDevelopmentAgainstAWebOriginOnADifferentPort()
    {
        var source = File.ReadAllText(HarnessFile);

        // The policy is environment-specific (#892), and the guard above only means something while the API boots in
        // Development; an environment rename would silently move the harness onto the production policy.
        Assert.Matches(@"ASPNETCORE_ENVIRONMENT:\s*'Development'", source);

        // And the two origins must stay distinct, otherwise same-origin traffic hides a broken allowlist entirely.
        Assert.Matches(@"while \(webUrl === apiUrl\)", source);
    }
}
