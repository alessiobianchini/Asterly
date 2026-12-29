using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Asterly.Api.Network;
using Microsoft.Extensions.Configuration;

namespace Asterly.Desktop;

internal sealed record UpdateCheckResult(
    bool UpdateAvailable,
    string LatestTag,
    string ReleaseUrl,
    string? SetupDownloadUrl,
    string? ChecksumsDownloadUrl);

internal static class GitHubUpdateService
{
    // Issue #302: the repository was renamed but the updater kept asking for the old one, so every release check on a
    // public install hit a 404 (or the wrong repo's releases). One constant, derived URLs: a second copy of the slug
    // is what went stale here.
    private const string RepoSlug = "alessiobianchini/Asterly";
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/" + RepoSlug + "/releases/latest";
    private const string ReleasePageUrl = "https://github.com/" + RepoSlug + "/releases";
    private const string SetupAssetName = "Asterly-Setup.exe";

    /// <summary>Asset name before the rename (issue 433). Releases publish both names with identical bytes, so a build that only knows this one keeps updating.</summary>
    private const string LegacySetupAssetName = "MAFBot-Setup.exe";

    /// <summary>Ceiling for a downloaded installer, well above the current ~120 MB build. Issue #302.</summary>
    internal const long MaxInstallerBytes = 512L * 1024 * 1024;

    /// <summary>Ceiling for the checksums asset, which is a handful of lines. Issue #302.</summary>
    internal const long MaxChecksumsBytes = 64 * 1024;

    /// <summary>Wall-clock budget for one update download, independent of the client's own timeout. Issue #302.</summary>
    internal static readonly TimeSpan DefaultDownloadDeadline = TimeSpan.FromMinutes(5);

    /// <summary>Ceiling on hops the updater walks itself, matching the inference path's policy (#261, decision 0003).</summary>
    internal const int MaxRedirectHops = 5;

    /// <summary>
    /// Where installers land on a real machine: <c>%LOCALAPPDATA%\MAFBot\updates</c>. Issue #672: it is a property and not
    /// an inline <c>Path.Combine</c> so <see cref="DownloadSetupAsync"/>
    /// can take an override - a test that resolved this folder itself deleted a live app's setup.exe.
    /// </summary>
    internal static string UpdatesDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MAFBot",
        "updates");

    internal static bool IsInstalledUnderProgramFiles(
        Func<string?> executablePathProbe,
        Func<string?> programFilesPathProbe)
    {
        ArgumentNullException.ThrowIfNull(executablePathProbe);
        ArgumentNullException.ThrowIfNull(programFilesPathProbe);

        var executablePath = executablePathProbe();
        var programFilesPath = programFilesPathProbe();
        if (string.IsNullOrWhiteSpace(executablePath) || string.IsNullOrWhiteSpace(programFilesPath))
        {
            // An unknown location must not authorize a self-update into a potentially protected folder.
            return true;
        }

        var relativePath = Path.GetRelativePath(
            Path.GetFullPath(programFilesPath),
            Path.GetFullPath(executablePath));

        return !Path.IsPathRooted(relativePath)
            && relativePath != ".."
            && !relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether an administrator owns updates on this machine (issue 1004): a per-machine install never self-updates,
    /// and the machine policy value <c>Updates:Enabled</c> of 0 switches the check off for every install. Both
    /// answers come from sources the local user cannot write, so the user settings file never turns it back on.
    /// </summary>
    internal static bool IsManagedByAdministrator(
        Func<string?> executablePathProbe,
        Func<string?> programFilesPathProbe,
        Func<bool> policyDisablesUpdates)
    {
        ArgumentNullException.ThrowIfNull(policyDisablesUpdates);
        return IsInstalledUnderProgramFiles(executablePathProbe, programFilesPathProbe) || policyDisablesUpdates();
    }

    /// <summary>
    /// The one way the update client is built. Issue #302: the framework's own redirect handling has to be off, because
    /// <see cref="SendVettedRequestAsync"/> is what checks every hop - and a hop it follows silently is a hop that never
    /// reaches the host allowlist, which is how a <c>*.github.com</c> response could probe loopback.
    /// </summary>
    public static HttpClient CreateUpdateClient(IConfiguration? configuration = null) => new(CreateUpdateHandler(configuration))
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    /// <summary>
    /// Kept as a separate factory, and as a <see cref="SocketsHttpHandler"/> rather than the <c>HttpClientHandler</c>
    /// that wraps it, so the redirect policy is readable from a test without a live server.
    /// </summary>
    internal static SocketsHttpHandler CreateUpdateHandler(IConfiguration? configuration = null)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
        NetworkProxyConfiguration.Configure(handler, configuration);
        return handler;
    }

    public static Version GetCurrentVersion()
    {
        var infoAttr = Assembly.GetEntryAssembly()?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (TryParseSemVer(infoAttr, out var infoVersion))
        {
            return infoVersion;
        }

        return Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(1, 0, 0);
    }

    public static bool TryParseSemVer(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var cleaned = raw.Trim().TrimStart('v', 'V');
        var plusIdx = cleaned.IndexOf('+');
        if (plusIdx >= 0) cleaned = cleaned[..plusIdx];
        var dashIdx = cleaned.IndexOf('-');
        if (dashIdx >= 0) cleaned = cleaned[..dashIdx];

        if (Version.TryParse(cleaned, out var parsed) && parsed is not null)
        {
            version = new Version(parsed.Major, Math.Max(0, parsed.Minor), Math.Max(0, parsed.Build));
            return true;
        }

        return false;
    }

    public static async Task<UpdateCheckResult?> CheckForUpdateAsync(
        HttpClient httpClient,
        Version currentVersion,
        CancellationToken ct)
    {
        var token = await ResolveGitHubTokenAsync(ct);
        using var response = await SendVettedRequestAsync(
            httpClient, LatestReleaseApiUrl, ct, "application/vnd.github+json", token);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                throw new InvalidOperationException(
                    "GitHub returned 404 Not Found. If the repository is private, set GITHUB_TOKEN or sign in with 'gh auth login'.");
            }

            throw new InvalidOperationException($"GitHub returned HTTP {(int)response.StatusCode}.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
        var root = doc.RootElement;

        var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? string.Empty : string.Empty;
        var htmlUrl = root.TryGetProperty("html_url", out var urlEl)
            ? urlEl.GetString() ?? ReleasePageUrl
            : ReleasePageUrl;

        if (!TryParseSemVer(tag, out var latestVersion))
        {
            return null;
        }

        string? setupUrl = null;
        string? legacySetupUrl = null;
        string? checksumsUrl = null;
        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsEl.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
                if (string.Equals(name, SetupAssetName, StringComparison.OrdinalIgnoreCase))
                {
                    setupUrl ??= GetAssetDownloadUrl(asset, token);
                }
                else if (string.Equals(name, LegacySetupAssetName, StringComparison.OrdinalIgnoreCase))
                {
                    legacySetupUrl ??= GetAssetDownloadUrl(asset, token);
                }
                else if (string.Equals(name, UpdateVerifier.ChecksumsAssetName, StringComparison.OrdinalIgnoreCase))
                {
                    checksumsUrl ??= GetAssetDownloadUrl(asset, token);
                }
            }
        }

        var normalizedCurrent = new Version(currentVersion.Major, Math.Max(0, currentVersion.Minor), Math.Max(0, currentVersion.Build));
        return new UpdateCheckResult(
            UpdateAvailable: latestVersion > normalizedCurrent,
            LatestTag: tag,
            ReleaseUrl: htmlUrl,
            SetupDownloadUrl: setupUrl ?? legacySetupUrl,
            ChecksumsDownloadUrl: checksumsUrl);
    }

    private static string? GetAssetDownloadUrl(JsonElement asset, string? token)
    {
        // For private repos with a token, the API asset URL + Accept: application/octet-stream works reliably.
        if (!string.IsNullOrWhiteSpace(token) &&
            asset.TryGetProperty("url", out var apiUrlEl) &&
            !string.IsNullOrWhiteSpace(apiUrlEl.GetString()))
        {
            return apiUrlEl.GetString();
        }

        return asset.TryGetProperty("browser_download_url", out var dlEl) ? dlEl.GetString() : null;
    }

    /// <summary>
    /// Downloads the installer and verifies it (published SHA-256, plus the pinned Authenticode signer on signed builds).
    /// Returns the path only when every check passed; otherwise the file is deleted and the method throws.
    /// </summary>
    /// <param name="maxBytes">Hard ceiling on the installer body; <see cref="MaxInstallerBytes"/> when not overridden.</param>
    /// <param name="deadline">Wall-clock budget for both fetches. The <see cref="HttpClient.Timeout"/> only covers the
    /// headers, so a body that trickles one chunk at a time used to hold the tray open indefinitely (#302).</param>
    /// <param name="updatesDirectory">Where the installer and its <c>.part</c> file are written; <see cref="UpdatesDirectory"/>
    /// when not overridden. Tests must pass a temporary folder: writing into the real one collides with a live app that is
    /// downloading at the same time, and its cleanup pass can delete a real setup.exe (#672).</param>
    /// <param name="log">Where the cleanup pass explains a file it could not delete; required and never defaulted to
    /// <see cref="Program.AppendLog"/>, which is the leak #234 removed from <see cref="RestartSupervisor"/>.</param>
    public static async Task<string> DownloadSetupAsync(
        HttpClient httpClient,
        string downloadUrl,
        string? checksumsUrl,
        string tag,
        Action<string> log,
        CancellationToken ct,
        long maxBytes = MaxInstallerBytes,
        TimeSpan? deadline = null,
        string? updatesDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(checksumsUrl))
        {
            throw new InvalidOperationException($"The release does not publish {UpdateVerifier.ChecksumsAssetName}, so the installer cannot be verified.");
        }

        using var deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadlineCts.CancelAfter(deadline ?? DefaultDownloadDeadline);
        var bounded = deadlineCts.Token;

        string checksums;
        using (var checksumsResponse = await SendAssetRequestAsync(httpClient, checksumsUrl, bounded))
        {
            // Issue #302: the cap is enforced on the bytes actually read, not only on the advertised Content-Length,
            // because a header is attacker-controlled while the body is what fills the disk.
            checksums = await ReadBoundedAsStringAsync(checksumsResponse, MaxChecksumsBytes, UpdateVerifier.ChecksumsAssetName, bounded);
        }
        var expectedSha256 = UpdateVerifier.FindChecksum(checksums, SetupAssetName)
            ?? UpdateVerifier.FindChecksum(checksums, LegacySetupAssetName);

        var safeTag = new string(tag.Where(c => char.IsLetterOrDigit(c) || c == '.' || c == '-').ToArray());
        var updatesDir = string.IsNullOrWhiteSpace(updatesDirectory) ? UpdatesDirectory : updatesDirectory;
        Directory.CreateDirectory(updatesDir);
        var targetPath = Path.Combine(updatesDir, $"Asterly-Setup-{safeTag}.exe");
        var partPath = targetPath + ".part";

        try
        {
            using var response = await SendAssetRequestAsync(httpClient, downloadUrl, bounded);
            await using var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None);
            await using var stream = await response.Content.ReadAsStreamAsync(bounded);
            await CopyBoundedAsync(stream, fs, maxBytes, bounded);
        }
        catch
        {
            // A partial file must never reach the verifier or a later run, so it is removed on every failure path.
            TryDelete(partPath);
            throw;
        }

        if (new FileInfo(partPath).Length <= 0)
        {
            File.Delete(partPath);
            throw new InvalidOperationException("Downloaded installer file is empty.");
        }

        try
        {
            UpdateVerifier.Verify(partPath, expectedSha256, UpdateVerifier.PinnedSignerSubject);
        }
        catch
        {
            File.Delete(partPath);
            throw;
        }

        File.Move(partPath, targetPath, overwrite: true);
        PruneSupersededInstallers(updatesDir, targetPath, log);
        return targetPath;
    }

    /// <summary>
    /// Removes installers left by earlier updates, keeping only the one just downloaded. Issue #810: every completed
    /// download used to stay in the updates folder forever, so a machine that updated a dozen times carried ~1.5 GB of
    /// dead installers that nothing ever reads - the installer runs from <paramref name="keepPath"/> and the tray only
    /// ever uses the path <see cref="DownloadSetupAsync"/> returns.
    /// </summary>
    /// <remarks>
    /// Scoped to the <c>Asterly-Setup-*.exe</c> / <c>MAFBot-Setup-*.exe</c> shapes (the pre-rename name, #433, accumulated
    /// the same way) and deliberately <em>not</em> to <c>.part</c> files: those belong to a download another instance may
    /// be streaming right now, which is the lesson of #672. Anything the deletion can fail on - a file locked by a
    /// crashed installer process, a folder that vanished mid-pass - is swallowed: the update itself already succeeded,
    /// and a cleanup that could abort it would trade a disk leak for a broken update button. It is swallowed <em>loudly</em>
    /// through <paramref name="log"/> because a folder this code can never clear leaks ~120 MB per update, and silent
    /// disk pressure on a desktop install surfaces weeks later as an unrelated failure.
    /// </remarks>
    /// <param name="log">Where an undeletable installer is reported. A parameter rather than <see cref="Program.AppendLog"/>
    /// so the locked-file test can assert the line instead of appending it to the machine's own desktop.log (#234).</param>
    private static void PruneSupersededInstallers(string updatesDir, string keepPath, Action<string> log)
    {
        foreach (var pattern in new[] { "Asterly-Setup-*.exe", "MAFBot-Setup-*.exe" })
        {
            string[] candidates;
            try
            {
                candidates = Directory.GetFiles(updatesDir, pattern);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var candidate in candidates)
            {
                if (string.Equals(Path.GetFullPath(candidate), keepPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    File.SetAttributes(candidate, FileAttributes.Normal);
                    File.Delete(candidate);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    log($"Update cleanup: could not delete {candidate} ({ex.Message}); it stays on disk until the next update.");
                }
            }
        }
    }

    /// <summary>Copies at most <paramref name="maxBytes"/>; exceeding the ceiling or running out of time throws.</summary>
    internal static async Task CopyBoundedAsync(Stream source, Stream destination, long maxBytes, CancellationToken ct)
    {
        if (source.CanSeek && source.Length > maxBytes)
        {
            throw new InvalidOperationException($"The installer download exceeded its {maxBytes / (1024 * 1024)} MiB limit.");
        }

        var buffer = new byte[81920];
        var total = 0L;
        while (true)
        {
            var read = await source.ReadAsync(buffer, ct);
            if (read <= 0)
            {
                return;
            }

            total += read;
            if (total > maxBytes)
            {
                throw new InvalidOperationException($"The installer download exceeded its {maxBytes / (1024 * 1024)} MiB limit.");
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), ct);
        }
    }

    private static async Task<string> ReadBoundedAsStringAsync(HttpResponseMessage response, long maxBytes, string what, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > maxBytes)
        {
            throw new InvalidOperationException($"{what} is unexpectedly large.");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var builder = new StringBuilder();
        var buffer = new char[8192];
        var total = 0L;
        using var reader = new StreamReader(stream);
        while (true)
        {
            var read = await reader.ReadBlockAsync(buffer, ct);
            if (read <= 0)
            {
                return builder.ToString();
            }

            total += read;
            if (total > maxBytes)
            {
                throw new InvalidOperationException($"{what} is unexpectedly large.");
            }

            builder.Append(buffer, 0, read);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Nothing else to do: the file is a temp artifact and every caller path that uses it re-verifies it.
        }
    }

    /// <summary>Sends an asset request and walks its redirects under the same vetting as the release check.</summary>
    private static Task<HttpResponseMessage> SendAssetRequestAsync(HttpClient httpClient, string url, CancellationToken ct) =>
        SendVettedRequestAsync(httpClient, url, ct, acceptForApiHost: null, token: null);

    /// <summary>
    /// Sends a GET on an address the updater derived itself, then follows redirects <em>by hand</em>: every hop is
    /// checked for https and the GitHub host allowlist before it is requested, so a <c>Location</c> pointing at
    /// loopback never becomes a request. The framework's own redirect handling would have followed it first and
    /// checked nothing, which is why <see cref="CreateUpdateClient"/> switches it off (#302, policy of decision 0003).
    /// The credential is re-attached only on <c>api.github.com</c>: a hop to another host must leave it behind rather
    /// than rely on <see cref="HttpClient"/> dropping it cross-origin (#267 measured that behaviour, it is not a contract).
    /// </summary>
    /// <param name="token">
    /// A token the caller already resolved, or <c>null</c> to resolve one per hop. The release check passes the token it
    /// resolved for the asset URLs, so one run cannot send two different credentials; the asset path resolves lazily
    /// because it has no other reason to shell out to <c>gh</c>.
    /// </param>
    private static async Task<HttpResponseMessage> SendVettedRequestAsync(
        HttpClient httpClient,
        string url,
        CancellationToken ct,
        string? acceptForApiHost,
        string? token)
    {
        var currentUrl = url;

        for (var hop = 0; ; hop++)
        {
            if (!Uri.TryCreate(currentUrl, UriKind.Absolute, out var uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                !IsAllowedGitHubDownloadHost(uri.Host))
            {
                throw new InvalidOperationException("Refusing to download update from an untrusted host.");
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("Asterly-Desktop", "1.0"));
            var isApiHost = string.Equals(uri.Host, "api.github.com", StringComparison.OrdinalIgnoreCase);
            if (isApiHost)
            {
                if (acceptForApiHost is not null)
                {
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(acceptForApiHost));
                }

                var credential = token ?? await ResolveGitHubTokenAsync(ct);
                if (!string.IsNullOrWhiteSpace(credential))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.Trim());
                }
            }

            var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!IsRedirect(response.StatusCode) || response.Headers.Location is not { } location)
            {
                try
                {
                    response.EnsureSuccessStatusCode();
                    return response;
                }
                catch
                {
                    response.Dispose();
                    throw;
                }
            }

            if (hop >= MaxRedirectHops)
            {
                response.Dispose();
                throw new InvalidOperationException($"The update download redirected more than {MaxRedirectHops} times.");
            }

            using (response)
            {
                currentUrl = location.IsAbsoluteUri ? location.ToString() : new Uri(uri, location).ToString();
            }
        }
    }

    private static bool IsRedirect(HttpStatusCode code) =>
        code is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect;

    /// <summary>
    /// Issue #224: hands the relaunch to the installer instead of trying to start the next version from here. The order
    /// is the whole fix - the exit marker reaches disk <em>before</em> the setup process is started, because a silent
    /// install can end this process through the Restart Manager before any shutdown code runs. A file left saying
    /// "running" reads as a crash, which would spend a restart attempt and start the old exe while the installer is
    /// still writing files. <see cref="LastExitKind.Clean"/> is also the kind the policy must never undo
    /// (<see cref="RestartSupervisor.Decide"/>), so exactly one thing brings the app back: the installer.
    /// </summary>
    /// <param name="log">Where this explains itself to desktop.log; required, never defaulted (#234).</param>
    /// <returns>Whether the installer was started. False means nothing was launched (or the launch failed, in which case the live marker is restored) and the app must keep running.</returns>
    internal static bool RelaunchViaInstaller(
        SessionJournal journal,
        string setupPath,
        string latestTag,
        Action<string> log,
        Action<string>? launchInstaller = null)
    {
        try
        {
            journal.MarkCleanExit();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Fail closed, the way RecordRestart does: an update we cannot prove we chose to stop would be read as a
            // crash by the keeper, which would restart the *old* exe over the installer's files. Keeping the app up is
            // the lesser failure - the installer can be run again by hand.
            log($"Update to {latestTag}: the setup was not started because {ex.Message} - the exit marker could not be written.");
            return false;
        }

        log($"Update to {latestTag}: handing the relaunch to the installer; this run exits cleanly so the watchdog stays out of it.");
        try
        {
            (launchInstaller ?? new Action<string>(LaunchSilentInstaller))(setupPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Issue 299: the setup never started (antivirus, UAC or SmartScreen cancelled, file gone), so nothing will
            // stop this process and it keeps running. Put the live marker back, otherwise the clean one written above
            // would silently disable crash recovery for the rest of the session.
            log($"Update to {latestTag}: the installer could not be started ({ex.Message}); this run keeps going.");
            try
            {
                journal.MarkRunning();
            }
            catch (Exception markEx) when (markEx is not OperationCanceledException)
            {
                log($"Update to {latestTag}: the live marker could not be restored ({markEx.Message}); crash recovery is off until the next start.");
            }

            return false;
        }

        return true;
    }

    public static void LaunchSilentInstaller(string setupPath)
    {
        Process.Start(new ProcessStartInfo(setupPath)
        {
            Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
            UseShellExecute = true
        });
    }

    private static bool IsAllowedGitHubDownloadHost(string host) =>
        string.Equals(host, "github.com", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(host, "api.github.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);

    private static async Task<string?> ResolveGitHubTokenAsync(CancellationToken ct)
    {
        var envToken = EnvironmentNames.Read("ASTERLY_GITHUB_TOKEN", "MAFBOT_GITHUB_TOKEN", Program.AppendLog)
            ?? Environment.GetEnvironmentVariable("GITHUB_TOKEN")
            ?? Environment.GetEnvironmentVariable("GH_TOKEN");
        if (!string.IsNullOrWhiteSpace(envToken))
        {
            return envToken.Trim();
        }

        try
        {
            using var process = Process.Start(new ProcessStartInfo("gh", "auth token")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            if (process is null)
            {
                return null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            var stdout = await process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token);
            return process.ExitCode == 0 && !string.IsNullOrWhiteSpace(stdout)
                ? stdout.Trim()
                : null;
        }
        catch
        {
            return null;
        }
    }
}
