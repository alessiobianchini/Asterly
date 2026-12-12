using System.Net.Http.Headers;
using Asterly.Api.Security;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Asterly.Api.Tests;

/// <summary>
/// Test clients authenticated with the host's access token (the API requires it on /api).
/// </summary>
internal static class TestAuth
{
    public static HttpClient CreateAuthenticatedClient(this WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        Authorize(client, factory.Services);
        return client;
    }

    public static void Authorize(HttpClient client, IServiceProvider services) =>
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", services.GetRequiredService<AccessGate>().Token);
}
