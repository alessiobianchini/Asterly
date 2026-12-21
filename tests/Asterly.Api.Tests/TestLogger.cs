using Microsoft.Extensions.Logging;

namespace Asterly.Api.Tests;

/// <summary>
/// Collects formatted log messages for assertions (#860). <see cref="SafeEndpointClientOriginTests"/> had the only
/// copy as a private nested class, so a test that needed a sink anywhere else had to duplicate it.
/// </summary>
internal sealed class ListLogger : ILogger
{
    public List<string> Lines { get; } = [];

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        Lines.Add(formatter(state, exception));
}

/// <summary>The same sink for a seam whose production constructor takes <c>ILogger&lt;T&gt;</c>.</summary>
internal sealed class ListLogger<T> : ILogger<T>
{
    private readonly ListLogger _inner = new();

    public List<string> Lines => _inner.Lines;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _inner.BeginScope(state);

    public bool IsEnabled(LogLevel logLevel) => _inner.IsEnabled(logLevel);

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        _inner.Log(logLevel, eventId, state, exception, formatter);
}
