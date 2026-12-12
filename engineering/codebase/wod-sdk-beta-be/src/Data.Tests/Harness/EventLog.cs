using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace WoD.Sdk.Beta.Be.Data.Tests.Harness;

/// <summary>Collects the event id of every log entry, so a test can assert which failure paths ran.</summary>
public sealed class EventLog : ILoggerProvider, ILogger
{
    private readonly ConcurrentQueue<int> _eventIds = [];

    /// <summary>The event ids logged so far, in order.</summary>
    public IReadOnlyCollection<int> EventIds => _eventIds;

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => this;

    /// <inheritdoc />
    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    /// <inheritdoc />
    public bool IsEnabled(LogLevel logLevel) => true;

    /// <inheritdoc />
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        _eventIds.Enqueue(eventId.Id);

    /// <inheritdoc />
    public void Dispose()
    {
    }
}
