using System.Net;
using System.Text;
using MAFBot.Desktop;

namespace MAFBot.Desktop.Tests;

/// <summary>
/// Issue #302: the updater asked the GitHub API for the wrong repository (it still said "MAFBot" after the rename to
/// "Asterly"), and the installer download was an unbounded <c>CopyToAsync</c> - a host that returns a header and then
/// streams forever, or an absurdly large body, pinned the tray on a download that no timeout would interrupt.
/// </summary>
public sealed class UpdateDownloadGuardsTests : IDisposable
{
    private readonly string _previousToken = Environment.GetEnvironmentVariable("MAFBOT_GITHUB_TOKEN") ?? string.Empty;

    public UpdateDownloadGuardsTests()
    {
        // Keeps ResolveGitHubTokenAsync from shelling out to `gh` (3s per call, and a real token on a dev machine).
        Environment.SetEnvironmentVariable("MAFBOT_GITHUB_TOKEN", "test-token");
    }

    public void Dispose() => Environment.SetEnvironmentVariable("MAFBOT_GITHUB_TOKEN", _previousToken);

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

    private static string ChecksumsLine(string sha) => $"{sha}  MAFBot-Setup.exe\n";

    private string PartPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "MAFBot",
        "updates",
        "MAFBot-Setup-v9.9.9.exe.part");

    private static Task<string> DownloadAsync(
        HttpClient client,
        long maxBytes,
        TimeSpan? deadline = null) =>
        GitHubUpdateService.DownloadSetupAsync(
            client,
            "https://github.com/alessiobianchini/Asterly/releases/download/v9.9.9/MAFBot-Setup.exe",
            "https://github.com/alessiobianchini/Asterly/releases/download/v9.9.9/SHA256SUMS",
            "v9.9.9",
            CancellationToken.None,
            maxBytes,
            deadline ?? TimeSpan.FromMinutes(5));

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

        public long BytesWrittenByTheClient { get; private set; }

        public InstallerHandler(string? checksumsBody, byte[]? body, long? declaredLength = null)
        {
            _checksumsBody = checksumsBody ?? string.Empty;
            _body = body;
            _declaredLength = declaredLength;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var isChecksums = request.RequestUri!.AbsolutePath.EndsWith("SHA256SUMS", StringComparison.OrdinalIgnoreCase);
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
