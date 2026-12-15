using System.Net;
using Asterly.Api.Plugins;

namespace Asterly.Api.Tests;

public class WebFetchSsrfTests
{
    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requested { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class EndlessStream : Stream
    {
        public long BytesServed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            Array.Fill(buffer, (byte)'a', offset, count);
            BytesServed += count;
            return count;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static HttpResponseMessage Redirect(string to) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(to) } };

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data/")]
    [InlineData("http://127.0.0.1:8080/admin")]
    [InlineData("http://192.168.1.1/")]
    public async Task Fetch_RedirectToPrivateAddress_IsRefusedAndNeverRequested(string target)
    {
        var handler = new StubHandler(req => req.RequestUri!.Host == "93.184.216.34" ? Redirect(target) : Ok("secret"));
        using var client = new HttpClient(handler);

        var (ok, text) = await SafeWebFetch.FetchAsync(client, new Uri("http://93.184.216.34/r"), CancellationToken.None);

        Assert.False(ok);
        Assert.Equal(SafeWebFetch.BlockedMessage, text);
        Assert.Single(handler.Requested);
    }

    [Fact]
    public async Task Fetch_RedirectToPublicAddress_IsFollowed()
    {
        var handler = new StubHandler(req => req.RequestUri!.AbsolutePath == "/r" ? Redirect("http://93.184.216.35/final") : Ok("hello"));
        using var client = new HttpClient(handler);

        var (ok, text) = await SafeWebFetch.FetchAsync(client, new Uri("http://93.184.216.34/r"), CancellationToken.None);

        Assert.True(ok);
        Assert.Equal("hello", text);
        Assert.Equal(2, handler.Requested.Count);
    }

    [Fact]
    public async Task Fetch_RedirectLoop_StopsAfterMaxRedirects()
    {
        var handler = new StubHandler(_ => Redirect("http://93.184.216.34/again"));
        using var client = new HttpClient(handler);

        var (ok, text) = await SafeWebFetch.FetchAsync(client, new Uri("http://93.184.216.34/"), CancellationToken.None);

        Assert.False(ok);
        Assert.Contains("Too many redirects", text);
        Assert.Equal(SafeWebFetch.MaxRedirects + 1, handler.Requested.Count);
    }

    [Fact]
    public async Task Fetch_HugeBody_IsCutAtTheCapWithoutReadingItAll()
    {
        var stream = new EndlessStream();
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) });
        using var client = new HttpClient(handler);

        var (ok, text) = await SafeWebFetch.FetchAsync(client, new Uri("http://93.184.216.34/big"), CancellationToken.None);

        Assert.True(ok);
        Assert.Equal(SafeWebFetch.MaxBodyBytes, text.Length);
        Assert.True(stream.BytesServed <= SafeWebFetch.MaxBodyBytes + 64 * 1024, $"served {stream.BytesServed}");
    }

    [Theory]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]
    public async Task Connect_HostResolvingToPrivateAddress_IsRefused(string host)
    {
        await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await SafeWebFetch.ConnectToSafeHostAsync(new DnsEndPoint(host, 80), null, CancellationToken.None));
    }

    [Fact]
    public async Task Connect_DnsRebindingToPrivateAddress_IsRefused()
    {
        // The pre-check saw a public address; at connect time the same name resolves to a private one.
        Task<IPAddress[]> Rebound(string _, CancellationToken __) => Task.FromResult(new[] { IPAddress.Parse("10.0.0.5") });

        await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await SafeWebFetch.ConnectToSafeHostAsync(new DnsEndPoint("attacker.example", 80), Rebound, CancellationToken.None));
    }

    [Fact]
    public async Task Connect_MixedPublicAndPrivateAnswers_IsRefused()
    {
        Task<IPAddress[]> Mixed(string _, CancellationToken __) =>
            Task.FromResult(new[] { IPAddress.Parse("93.184.216.34"), IPAddress.Parse("127.0.0.1") });

        await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await SafeWebFetch.ConnectToSafeHostAsync(new DnsEndPoint("attacker.example", 80), Mixed, CancellationToken.None));
    }

    [Fact]
    public void CreateHandler_NeverDelegatesVettingToASystemProxy()
    {
        // A proxy makes the handler hand context.DnsEndPoint, which ConnectCallback vets, the proxy's address
        // instead of the target's: the guard then passes a trusted internal proxy and the model's URL leaves for
        // whatever the target resolves to, unvetted. web_fetch must therefore refuse to use one at all.
        using var handler = SafeWebFetch.CreateHandler();

        Assert.False(handler.UseProxy);
        Assert.False(handler.AllowAutoRedirect);
        Assert.NotNull(handler.ConnectCallback);
    }

    [Theory]
    [InlineData("http://224.0.0.1/")]
    [InlineData("http://255.255.255.255/")]
    [InlineData("http://[64:ff9b::7f00:1]/")]
    [InlineData("http://[64:ff9b::a9fe:a9fe]/")]
    public void PrivateOrLoopbackHost_BlocksMulticastBroadcastAndNat64(string url)
    {
        Assert.True(WebSearchPluginProvider.IsPrivateOrLoopbackHost(new Uri(url)));
    }

    [Fact]
    public void PrivateOrLoopbackHost_AllowsPublicNat64Address()
    {
        Assert.False(WebSearchPluginProvider.IsPrivateOrLoopbackHost(new Uri("http://[64:ff9b::5db8:d822]/")));
    }
}
