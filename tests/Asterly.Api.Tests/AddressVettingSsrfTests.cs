using System.Net;
using Asterly.Api.Plugins;

namespace Asterly.Api.Tests;

/// <summary>
/// #625: the vetting behind web_fetch treated every IPv6 outside loopback/link-local/site-local/multicast/ULA
/// as public, so the transition mechanisms that live INSIDE global unicast (6to4 2002::/16, Teredo 2001::/32)
/// handed the model a route to a private IPv4 carried in the address itself, and the NAT64 local-traversal
/// prefix 64:ff9b:1::/48 was skipped while 64:ff9b::/96 was unwrapped. Fail closed: an IPv6 address is fetched
/// only from global unicast outside those ranges, and non-routable IPv4 ranges are refused up front instead of
/// burning the 30-second fetch timeout on a destination that can never answer.
/// </summary>
public class AddressVettingSsrfTests
{
    private static bool IsRefused(string address) =>
        WebSearchPluginProvider.IsPrivateOrReservedAddress(IPAddress.Parse(address));

    [Theory]
    // IPv6 transition mechanisms whose embedded IPv4 is loopback or private (AC 1).
    [InlineData("2002:7f00:1::")]                                  // 6to4 -> 127.0.0.1
    [InlineData("2002:0a00:0501::")]                              // 6to4 -> 10.0.5.1
    [InlineData("2002:a9fe:a9fe::")]                              // 6to4 -> 169.254.169.254
    [InlineData("2001:0000:4136:e378:8000:63bf:3fff:fdd2")]       // Teredo 2001:0000::/32
    [InlineData("2001:0000::1")]                                  // Teredo block, minimal form
    [InlineData("2001:0010::1")]                                  // ORCHIDv2 2001:0010::/28, locally assigned
    [InlineData("2001:0020::1")]                                  // 6to4 site prefix (AAP) 2001:0020::/28
    [InlineData("2001:01ff:ffff::")]                              // top of 2001::/23, still not global unicast
    [InlineData("64:ff9b:1::7f00:1")]                             // NAT64 local-traversal prefix, not /96
    // IPv6 that is not global unicast at all (AC 2).
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("::ffff:127.0.0.1")]                              // IPv4-mapped loopback
    [InlineData("fe80::1")]                                       // link-local
    [InlineData("fec0::1")]                                       // deprecated site-local
    [InlineData("fd12:3456:7890::1")]                             // ULA fc00::/7
    [InlineData("ff02::1")]                                       // multicast
    [InlineData("2001:db8::1")]                                   // documentation 2001:db8::/32
    // IPv4 that is never routable, so refusing it is faster than timing out (AC 3).
    [InlineData("0.0.0.0")]
    [InlineData("10.0.5.1")]
    [InlineData("100.64.0.1")]                                    // CGNAT
    [InlineData("127.0.0.1")]
    [InlineData("169.254.169.254")]                               // link-local / cloud metadata
    [InlineData("172.16.0.1")]
    [InlineData("192.0.0.1")]                                     // IETF protocol assignments
    [InlineData("192.0.2.1")]                                     // TEST-NET-1
    [InlineData("192.88.99.1")]                                   // deprecated 6to4 relay anycast
    [InlineData("198.18.0.1")]                                    // benchmarking 198.18.0.0/15
    [InlineData("198.19.255.254")]
    [InlineData("198.51.100.1")]                                  // TEST-NET-2
    [InlineData("203.0.113.1")]                                   // TEST-NET-3
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    public void Vetting_RefusesTransitionAndNonRoutableAddresses(string address)
    {
        Assert.True(IsRefused(address), $"{address} must be refused before any connect");
    }

    [Theory]
    // Ordinary global unicast must keep working, otherwise the gate is a denial of service on the internet.
    [InlineData("2001:4860:4860::8888")]                          // Google DNS, global unicast
    [InlineData("2606:2800:220:1:2d0d:b9ff:44a8:d470")]           // example.com over IPv6
    [InlineData("2001:200:db8::7")]                              // APNIC legacy global unicast
    [InlineData("64:ff9b::808:808")]                              // NAT64 64:ff9b::/96 -> 8.8.8.8 (public)
    [InlineData("::ffff:93.184.216.34")]                          // IPv4-mapped public
    [InlineData("8.8.8.8")]
    [InlineData("93.184.216.34")]
    [InlineData("140.82.121.4")]
    [InlineData("100.128.0.1")]                                   // outside the CGNAT 100.64.0.0/10 range
    public void Vetting_AllowsPublicAddresses(string address)
    {
        Assert.False(IsRefused(address), $"{address} is a public destination and must not be refused");
    }

    [Fact]
    public async Task Connect_HostResolvingTo6to4AddressCarryingLoopback_IsRefusedWithoutLeakingTheUrl()
    {
        Task<IPAddress[]> SixToFourToLocalhost(string _, CancellationToken __) =>
            Task.FromResult(new[] { IPAddress.Parse("2002:7f00:1::") });

        var exception = await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await SafeWebFetch.ConnectToSafeHostAsync(new DnsEndPoint("attacker.example", 80), SixToFourToLocalhost, CancellationToken.None));

        Assert.Equal(SafeWebFetch.BlockedMessage, exception.Message);
    }

    [Theory]
    [InlineData("http://[2002:7f00:1::]/")]
    [InlineData("http://[2001:db8::1]/")]
    [InlineData("http://[64:ff9b:1::a9fe:a9fe]/")]
    public void HostVetting_RefusesLiteralTransitionAddress(string url)
    {
        Assert.True(WebSearchPluginProvider.IsPrivateOrLoopbackHost(new Uri(url)));
    }
}
