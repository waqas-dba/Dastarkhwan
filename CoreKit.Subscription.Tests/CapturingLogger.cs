using Microsoft.Extensions.Logging;

namespace CoreKit.Subscription.Tests;

/// <summary>
/// Minimal capturing logger for the D-060 (Theme G / QA-8) logging pins: records
/// each entry's level, formatted message and exception so a test can assert that
/// a settlement/lifecycle decision was logged (and at what level) without a
/// logging framework. There was no capturing-logger fake in any suite before
/// D-060 — tests elsewhere use NullLogger — so this is the smallest honest
/// harness for the new pins.
/// </summary>
public sealed class CapturingLogger<T> : ILogger<T>
{
    public List<(LogLevel Level, string Message, Exception? Error)> Entries { get; } = new();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
        => Entries.Add((logLevel, formatter(state, exception), exception));
}
