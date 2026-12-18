using System.Net;
using System.Net.Http;
using Microsoft.Extensions.Configuration;

namespace Asterly.Api.Network;

public static class NetworkProxyConfiguration
{
    private const string UseDefaultCredentialsKey = "Network:Proxy:UseDefaultCredentials";
    private const string ProxyUrlKey = "Network:Proxy:Url";

    public static void Configure(SocketsHttpHandler handler, IConfiguration? configuration)
    {
        ArgumentNullException.ThrowIfNull(handler);

        var credentials = ReadUseDefaultCredentials(configuration)
            ? CredentialCache.DefaultCredentials
            : null;
        handler.UseProxy = true;
        handler.DefaultProxyCredentials = credentials;

        var proxyUrl = configuration?[ProxyUrlKey];
        if (string.IsNullOrWhiteSpace(proxyUrl))
        {
            return;
        }

        if (!Uri.TryCreate(proxyUrl, UriKind.Absolute, out var address)
            || (address.Scheme != Uri.UriSchemeHttp && address.Scheme != Uri.UriSchemeHttps)
            || !string.IsNullOrEmpty(address.UserInfo))
        {
            throw new InvalidOperationException(
                $"Configuration value '{ProxyUrlKey}' must be an absolute HTTP or HTTPS proxy URL without embedded credentials.");
        }

        handler.Proxy = new WebProxy(address) { Credentials = credentials };
    }

    private static bool ReadUseDefaultCredentials(IConfiguration? configuration)
    {
        var value = configuration?[UseDefaultCredentialsKey];
        if (value is null)
        {
            return OperatingSystem.IsWindows();
        }

        if (bool.TryParse(value, out var useDefaultCredentials))
        {
            return useDefaultCredentials;
        }

        throw new InvalidOperationException(
            $"Configuration value '{UseDefaultCredentialsKey}' must be 'true' or 'false'.");
    }
}
