using Microsoft.Extensions.Configuration;

namespace Asterly.Api.Tests;

/// <summary>
/// Configuration sources for tests that care about the approval floor (#852).
/// A missing <see cref="IConfiguration"/> is no longer a way to say "this install has no floor": the seams that take it
/// as an optional parameter obtain it from a service provider, so not knowing the floor has to read as the restrictive
/// answer. A test that wants an unmonitored install has to supply a source that mentions the key nowhere, which is
/// what <see cref="NoFloor"/> is. Naming it here keeps that intent visible at every call site that needs it.
/// </summary>
internal static class TestConfiguration
{
    /// <summary>An install that says nothing about the floor, so bots run at their own stored policy.</summary>
    public static IConfigurationRoot NoFloor() => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>())
        .Build();
}
