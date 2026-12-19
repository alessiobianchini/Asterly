using System.Net;
using Microsoft.Extensions.Configuration;
using System.Text;
using Asterly.Desktop;

namespace Asterly.Desktop.Tests;

/// <summary>
/// Issue #302: the updater asked the GitHub API for the wrong repository (it still said "MAFBot" after the rename to
/// "Asterly"), and the installer download was an unbounded <c>CopyToAsync</c> - a host that returns a header and then
/// streams forever, or an absurdly large body, pinned the tray on a download that no timeout would interrupt.
/// </summary>
public sealed class UpdateDownloadGuardsTests : IDisposable
{
    private readonly string _previousToken = Environment.GetEnvironmentVariable("MAFBOT_GITHUB_TOKEN") ?? string.Empty;

    // Issue #672: every installer this file downloads goes here instead of the real updates folder, so the suite can
    // neither collide with a live app's .part file nor delete a setup.exe the user is about to run.
    private readonly string _updatesDir = Directory.CreateTempSubdirectory("asterly-updates-tests-").FullName;

    public UpdateDownloadGuardsTests()
    {
        // Keeps ResolveGitHubTokenAsync from shelling out to `gh` (3s per call, and a real token on a dev machine).
        Environment.SetEnvironmentVariable("MAFBOT_GITHUB_TOKEN", "test-token");
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("MAFBOT_GITHUB_TOKEN", _previousToken);
        try { Directory.Delete(_updatesDir, recursive: true); }
        catch (IOException) { }      // a lingering handle must not fail the run: the OS reclaims %TEMP%
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task TheReleaseCheckAsksTheActualRepository()
    {
        var handler = new RecordingHandler(new StringContent("""{"tag_name":"v9.9.9","assets":[]}"""));
        using var client = new HttpClient(handler);

        var result = await GitHubUpdateService.CheckForUpdateAsync(client, new Version(1, 0, 0), CancellationToken.None);

        Assert.NotNull(result);
        Assert.Single(handler.RequestUrls);
        Assert.Equal("https://api.github.com/repos/alessiobianchini/Asterly/releases/latest", handler.RequestUrls[0].ToString());
    }

    [Fact]
    public async Task TheReleasePageFallbackAlsoPointsAtTheActualRepository()
    {
        var handler = new RecordingHandler(new StringContent("""{"tag_name":"v9.9.9"}"""));
        using var client = new HttpClient(handler);

        var result = await GitHubUpdateService.CheckForUpdateAsync(client, new Version(1, 0, 0), CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("https://github.com/alessiobianchini/Asterly/releases", result.ReleaseUrl);
    }

    private static string ReleaseJson(params string[] assetNames) =>
        "{\"tag_name\":\"v9.9.9\",\"assets\":[" + string.Join(",", assetNames.Select(n =>
            $"{{\"name\":\"{n}\",\"url\":\"https://api.github.com/assets/{n}\",\"browser_download_url\":\"https://github.com/x/{n}\"}}")) + "]}";

    [Fact]
    public async Task TheReleaseCheckPrefersTheAsterlySetupAsset()
    {
        // Issue 433: releases publish both names with identical bytes; a new build takes the new one.
        using var client = new HttpClient(new RecordingHandler(new StringContent(ReleaseJson("MAFBot-Setup.exe", "Asterly-Setup.exe", "SHA256SUMS"))));

        var result = await GitHubUpdateService.CheckForUpdateAsync(client, new Version(1, 0, 0), CancellationToken.None);

        Assert.EndsWith("Asterly-Setup.exe", result!.SetupDownloadUrl, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheReleaseCheckFallsBackToTheOldSetupAssetName()
    {
        using var client = new HttpClient(new RecordingHandler(new StringContent(ReleaseJson("MAFBot-Setup.exe", "SHA256SUMS"))));

        var result = await GitHubUpdateService.CheckForUpdateAsync(client, new Version(1, 0, 0), CancellationToken.None);

        Assert.EndsWith("MAFBot-Setup.exe", result!.SetupDownloadUrl, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheChecksumOfTheAsterlyNameIsEnoughToAcceptTheDownload()
    {
        var body = new byte[256];
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body)).ToLowerInvariant();
        var handler = new InstallerHandler(checksumsBody: $"{sha}  Asterly-Setup.exe\n", body: body);
        using var client = new HttpClient(handler);

        var path = await DownloadAsync(client, maxBytes: 1 << 20);

        try { Assert.True(File.Exists(path)); }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task AnInstallerAbsentFromTheChecksumsIsStillRefused()
    {
        var handler = new InstallerHandler(checksumsBody: $"{new string('a', 64)}  Other.exe\n", body: new byte[64]);
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<InvalidOperationException>(() => DownloadAsync(client, maxBytes: 1 << 20));
    }

    [Fact]
    public async Task AnInstallerLargerThanTheCapIsRefusedBeforeItIsHashed()
    {
        var handler = new InstallerHandler(checksumsBody: ChecksumsLine(new string('a', 64)), body: new byte[4096]);
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => DownloadAsync(client, maxBytes: 1024));

        Assert.Contains("exceeded", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(PartPath), "the oversized download must not stay on disk");
    }

    [Fact]
    public async Task ABodyThatIgnoresItsOwnContentLengthIsStillCapped()
    {
        // Content-Length claims 10 bytes; the stream then yields 4 KiB. Trusting the header would let the cap be bypassed.
        var handler = new InstallerHandler(checksumsBody: ChecksumsLine(new string('a', 64)), body: new byte[4096], declaredLength: 10);
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<InvalidOperationException>(() => DownloadAsync(client, maxBytes: 1024));
    }

    [Fact]
    public async Task AStalledBodyIsCutShortByTheDeadlineToken()
    {
        // The body stall itself is a HttpClient-pipeline detail; what the updater owns is the copy loop, which used to
        // be a bare CopyToAsync(fs, ct). If the loop ignores its token, no deadline can ever interrupt a trickle.
        await using var destination = new MemoryStream();
        using var deadlineCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GitHubUpdateService.CopyBoundedAsync(new StallingStream(), destination, maxBytes: 1 << 20, deadlineCts.Token));
        var elapsed = TimeSpan.FromSeconds((System.Diagnostics.Stopwatch.GetTimestamp() - started) / (double)System.Diagnostics.Stopwatch.Frequency);

        Assert.True(elapsed < TimeSpan.FromSeconds(10), $"the copy loop waited {elapsed.TotalSeconds:N1}s for a stream that never finished");
    }

    [Fact]
    public async Task AChecksumsBodyLargerThanItsCapIsRefused()
    {
        var handler = new InstallerHandler(checksumsBody: new string('x', 200_000), body: Array.Empty<byte>());
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<InvalidOperationException>(() => DownloadAsync(client, maxBytes: 1 << 20));
    }

    [Fact]
    public async Task TheDeadlineReachesTheRequestPipeline()
    {
        // Without this, the copy-loop test above proves nothing end to end: the deadline only cuts a download short if
        // the token it owns is the token HttpClient hands to the send. Measured, not assumed, and never left hanging.
        var handler = new TokenObservingHandler();
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };

        await Assert.ThrowsAnyAsync<Exception>(() =>
            DownloadAsync(client, maxBytes: 1 << 20, deadline: TimeSpan.FromMilliseconds(150)));

        Assert.True(handler.RequestTokenCanceled, "the download deadline never reached the request's cancellation token");
    }

    [Fact]
    public async Task ALegitimateGitHubHopIsFollowedAndCarriesNoCredential()
    {
        // GitHub's asset URLs answer 302 and point at objects.githubusercontent.com, so refusing every hop would break
        // updating entirely. What must not survive the hop is the bearer token (#267 measured that the framework drops
        // it, which is exactly why the code does not depend on that and only re-attaches it for api.github.com).
        var handler = new InstallerHandler(
            checksumsBody: ChecksumsLine(new string('a', 64)),
            body: new byte[64],
            redirectTo: "https://objects.githubusercontent.com/installer", redirectForever: false);

        await Assert.ThrowsAnyAsync<Exception>(() => DownloadFromAssetApiAsync(handler));

        var assetHops = handler.RequestUrls
            .Where(u => !u.AbsolutePath.EndsWith("SHA256SUMS", StringComparison.OrdinalIgnoreCase))
            .ToList();
        Assert.Equal(2, assetHops.Count);
        Assert.Equal("objects.githubusercontent.com", assetHops[1].Host);
        Assert.Equal("api.github.com", handler.CredentialHosts[^2]);
        Assert.True(handler.CredentialHosts[^1] is null, "the bearer must not travel to a host the updater did not ask for");
    }

    [Fact]
    public async Task AHopToAHostOutsideGitHubIsNeverRequested()
    {
        // A redirect is attacker-reachable content on a response we did not ask for: a hop to loopback would turn the
        // update check into an SSRF probe of the user's machine.
        var handler = new InstallerHandler(
            checksumsBody: ChecksumsLine(new string('a', 64)),
            body: new byte[64],
            redirectTo: "http://127.0.0.1:11434/MAFBot-Setup.exe");
        using var client = new HttpClient(handler);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => DownloadAsync(client, maxBytes: 1 << 20));

        Assert.Contains("untrusted host", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(handler.RequestUrls, u => u.Host == "127.0.0.1");
        Assert.False(File.Exists(PartPath), "a refused download must not leave a file behind");
    }

    [Fact]
    public async Task ARedirectLoopStopsAtTheHopCeiling()
    {
        var handler = new InstallerHandler(
            checksumsBody: ChecksumsLine(new string('a', 64)),
            body: new byte[64],
            redirectTo: "https://github.com/alessiobianchini/Asterly/loop", redirectForever: true);
        using var client = new HttpClient(handler);

        await Assert.ThrowsAsync<InvalidOperationException>(() => DownloadAsync(client, maxBytes: 1 << 20));

        Assert.InRange(handler.RequestUrls.Count, 2, GitHubUpdateService.MaxRedirectHops + 3);
    }

    [Fact]
    public void TheUpdateClientLeavesRedirectWalkingToTheService()
    {
        // If the client follows hops on its own the vetting in SendVettedRequestAsync never sees them: the policy and
        // the walk have to be decided in one place, which is why the tray does not build the client inline anymore.
        using var client = GitHubUpdateService.CreateUpdateClient();
        Assert.Equal(TimeSpan.FromSeconds(30), client.Timeout);

        using var handler = GitHubUpdateService.CreateUpdateHandler();
        Assert.False(handler.AllowAutoRedirect);
        Assert.Same(
            OperatingSystem.IsWindows() ? CredentialCache.DefaultCredentials : null,
            handler.DefaultProxyCredentials);
    }

    [Fact]
    public void TheUpdaterUsesConfiguredProxyAndKeepsCredentialsOnTheProxy()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Network:Proxy:UseDefaultCredentials"] = "true",
                ["Network:Proxy:Url"] = "http://proxy.example.test:8080"
            })
            .Build();

        using var handler = GitHubUpdateService.CreateUpdateHandler(configuration);
        var proxy = Assert.IsType<WebProxy>(handler.Proxy);

        Assert.Equal(new Uri("http://proxy.example.test:8080"), proxy.Address);
        Assert.Same(CredentialCache.DefaultCredentials, proxy.Credentials);
        Assert.Same(CredentialCache.DefaultCredentials, handler.DefaultProxyCredentials);
    }

    // ---- Issue #810: the downloaded installer is kept forever, so every update leaves ~120 MB in the updates folder.

    [Fact]
    public async Task ACompletedUpdateLeavesOnlyTheInstallerItDownloaded()
    {
        // The shape of a machine that updated three times: one completed installer per release, none of them ever removed.
        var older = Path.Combine(_updatesDir, "Asterly-Setup-v9.9.7.exe");
        var recent = Path.Combine(_updatesDir, "Asterly-Setup-v9.9.8.exe");
        var legacy = Path.Combine(_updatesDir, "MAFBot-Setup-v9.9.6.exe");
        var unrelated = Path.Combine(_updatesDir, "release-notes.txt");
        Directory.CreateDirectory(_updatesDir);
        foreach (var file in new[] { older, recent, legacy, unrelated })
        {
            File.WriteAllText(file, "stale");
        }

        var body = new byte[256];
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body)).ToLowerInvariant();
        using var client = new HttpClient(new InstallerHandler(checksumsBody: $"{sha}  Asterly-Setup.exe\n", body: body));

        var path = await DownloadAsync(client, maxBytes: 1 << 20);

        Assert.True(File.Exists(path), "the installer just downloaded must survive its own cleanup pass");
        Assert.False(File.Exists(older), "a superseded installer is dead weight the update folder never releases (#810)");
        Assert.False(File.Exists(recent), "a superseded installer is dead weight the update folder never releases (#810)");
        Assert.False(File.Exists(legacy), "the pre-rename installer name accumulates the same way and must go too (#810)");
        Assert.True(File.Exists(unrelated), "the cleanup pass is scoped to installers and must not sweep the folder");
    }

    [Fact]
    public async Task PruningNeverTouchesAnotherInstancesPartialDownload()
    {
        // #672 is the reason this folder was made injectable: a live second instance may be mid-download right now.
        // Its .part file belongs to a running transfer, so the prune pass is restricted to completed installers.
        var foreignPart = Path.Combine(_updatesDir, "Asterly-Setup-v10.0.0.exe.part");
        Directory.CreateDirectory(_updatesDir);
        File.WriteAllText(foreignPart, "in flight");

        var body = new byte[256];
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body)).ToLowerInvariant();
        using var client = new HttpClient(new InstallerHandler(checksumsBody: $"{sha}  Asterly-Setup.exe\n", body: body));

        var path = await DownloadAsync(client, maxBytes: 1 << 20);

        Assert.True(File.Exists(path));
        Assert.True(File.Exists(foreignPart), "deleting another process's .part breaks its download (#672 lesson)");
    }

    [Fact]
    public async Task AnInstallerThatCannotBeDeletedDoesNotFailTheUpdate()
    {
        // A stale installer held open by a crashed setup process is routine on a real machine; the user already got the
        // update they asked for, so cleanup must degrade to a no-op, never to a failed update.
        var stuck = Path.Combine(_updatesDir, "Asterly-Setup-v9.9.8.exe");
        Directory.CreateDirectory(_updatesDir);
        File.WriteAllText(stuck, "stale");

        var body = new byte[256];
        var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body)).ToLowerInvariant();
        using var client = new HttpClient(new InstallerHandler(checksumsBody: $"{sha}  Asterly-Setup.exe\n", body: body));

        var logged = new List<string>();
        using (new FileStream(stuck, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var path = await DownloadAsync(client, maxBytes: 1 << 20, log: logged.Add);
            Assert.True(File.Exists(path), "the downloaded update must survive a file the cleanup pass could not remove");
            Assert.True(File.Exists(stuck), "an undeletable installer is left for the next update, not forced");
        }

        // #818: the leak has to be diagnosable from desktop.log alone, so the line names the file it could not remove -
        // and it lands here, in a collector, rather than in the machine's own log.
        var line = Assert.Single(logged);
        Assert.Contains(Path.GetFileName(stuck), line, StringComparison.Ordinal);
    }

    private static string ChecksumsLine(string sha) => $"{sha}  MAFBot-Setup.exe\n";

    /// <summary>
    /// The sink the production call site would pass (<c>Program.AppendLog</c>). Never the real one: #818 makes the prune
    /// pass log an installer it could not delete, and a test that let that reach desktop.log is the leak #234 removed
    /// from <see cref="RestartSupervisor"/>. The locked-file test swaps in a collector and asserts the line names the file.
    /// </summary>
    private static void ThrowawayLog(string message) { }

    /// <summary>
    /// The asset URL the real code builds when a token is available (<see cref="GetAssetDownloadUrl"/>): the API host,
    /// which is also the only hop that carries the bearer. A download URL on github.com would prove nothing about the
    /// credential surviving a hop, because it never travels in the first place.
    /// </summary>
    private Task<string> DownloadFromAssetApiAsync(InstallerHandler handler, long maxBytes = 1 << 20) =>
        GitHubUpdateService.DownloadSetupAsync(
            new HttpClient(handler),
            "https://api.github.com/repos/alessiobianchini/Asterly/releases/assets/12345",
            "https://github.com/alessiobianchini/Asterly/releases/download/v9.9.9/SHA256SUMS",
            "v9.9.9",
            ThrowawayLog,
            CancellationToken.None,
            maxBytes,
            TimeSpan.FromMinutes(5),
            _updatesDir);

    private string PartPath => Path.Combine(_updatesDir, "Asterly-Setup-v9.9.9.exe.part");

    private Task<string> DownloadAsync(
        HttpClient client,
        long maxBytes,
        TimeSpan? deadline = null,
        Action<string>? log = null) =>
        GitHubUpdateService.DownloadSetupAsync(
            client,
            "https://github.com/alessiobianchini/Asterly/releases/download/v9.9.9/MAFBot-Setup.exe",
            "https://github.com/alessiobianchini/Asterly/releases/download/v9.9.9/SHA256SUMS",
            "v9.9.9",
            log ?? ThrowawayLog,
            CancellationToken.None,
            maxBytes,
            deadline ?? TimeSpan.FromMinutes(5),
            _updatesDir);

    private static async Task<TimeSpan> MeasureAsync(Func<Task> action)
    {
        var start = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            await action();
        }
        catch (InvalidOperationException)
        {
        }

        return TimeSpan.FromSeconds((System.Diagnostics.Stopwatch.GetTimestamp() - start) / (double)System.Diagnostics.Stopwatch.Frequency);
    }

    /// <summary>Writes a chunk, then never finishes: the shape of a trickle that no Content-Length can describe.</summary>
    private sealed class StallingStream : Stream
    {
        private bool _wroteOnce;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_wroteOnce)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }

            _wroteOnce = true;
            buffer[offset] = 0;
            return 1;
        }

        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class TokenObservingHandler : HttpMessageHandler
    {
        public bool RequestTokenCanceled { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("SHA256SUMS", StringComparison.OrdinalIgnoreCase))
            {
                // A slow-but-alive checksums response: the only way out is the deadline's token.
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    RequestTokenCanceled = true;
                    throw;
                }
            }

            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<Uri> RequestUrls { get; } = [];

        private readonly HttpContent _content;

        public RecordingHandler(HttpContent content) => _content = content;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUrls.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = _content });
        }
    }

    /// <summary>Serves SHA256SUMS then the installer; a null body never finishes, which is the stall #302 must not inherit.</summary>
    private sealed class InstallerHandler : HttpMessageHandler
    {
        private readonly string _checksumsBody;
        private readonly byte[]? _body;
        private readonly long? _declaredLength;
        private readonly string? _redirectTo;
        private readonly bool _redirectForever;
        private bool _visitedAsset;

        public long BytesWrittenByTheClient { get; private set; }

        /// <summary>Every address the client actually asked for, in order - so a refused hop is provably absent.</summary>
        public List<Uri> RequestUrls { get; } = [];

        /// <summary>Host of the requests that carried a credential; null where the header was absent.</summary>
        public List<string?> CredentialHosts { get; } = [];

        public InstallerHandler(
            string? checksumsBody,
            byte[]? body,
            long? declaredLength = null,
            string? redirectTo = null,
            bool redirectForever = false)
        {
            _checksumsBody = checksumsBody ?? string.Empty;
            _body = body;
            _declaredLength = declaredLength;
            _redirectTo = redirectTo;
            _redirectForever = redirectForever;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            RequestUrls.Add(uri);
            CredentialHosts.Add(request.Headers.Authorization is null ? null : uri.Host);
            var isChecksums = uri.AbsolutePath.EndsWith("SHA256SUMS", StringComparison.OrdinalIgnoreCase);
            if (!isChecksums && _redirectTo is not null && (_redirectForever || !_visitedAsset))
            {
                _visitedAsset = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found)
                {
                    Headers = { Location = new Uri(_redirectTo) }
                });
            }

            HttpContent content = isChecksums
                ? new StringContent(_checksumsBody, Encoding.UTF8)
                : new ThrottledContent(_body, _declaredLength ?? _body?.LongLength ?? 0);
            if (!isChecksums && _body is not null)
            {
                BytesWrittenByTheClient = _body.LongLength;
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private sealed class ThrottledContent(byte[]? body, long declaredLength) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = declaredLength;
            return true;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var token = CancellationToken.None;
            if (body is null)
            {
                await stream.WriteAsync(new byte[64], token);
                await Task.Delay(Timeout.Infinite, token);
                return;
            }

            await stream.WriteAsync(body, token);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken) =>
            SerializeToStreamAsync(stream, context);
    }
}
