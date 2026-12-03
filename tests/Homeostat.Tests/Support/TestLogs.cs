using Microsoft.Extensions.Logging;

namespace Homeostat.Tests;

/// <summary>
/// Collects log entries, every level and category, with their exception. Register it with
/// <c>services.AddSingleton&lt;ILoggerProvider&gt;(logs)</c>, or create a logger with <see cref="CreateLogger"/> for a
/// component built by hand.
/// </summary>
internal sealed class TestLogs : ILoggerProvider
{
    private readonly List<Entry> _entries = [];

    public sealed record Entry(LogLevel Level, string Category, string Message, Exception? Exception);

    public IReadOnlyList<Entry> Entries
    {
        get
        {
            lock (_entries)
            {
                return [.. _entries];
            }
        }
    }

    /// <summary>The messages logged at <paramref name="level"/>.</summary>
    public IReadOnlyList<string> Messages(LogLevel level) => Entries.Where(e => e.Level == level).Select(e => e.Message).ToArray();

    /// <summary>Whether a message at <paramref name="level"/> contains <paramref name="text"/>.</summary>
    public bool Contains(LogLevel level, string text) => Entries.Any(e => e.Level == level && e.Message.Contains(text, StringComparison.Ordinal));

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(TestLogs owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (owner._entries)
            {
                owner._entries.Add(new Entry(logLevel, category, formatter(state, exception), exception));
            }
        }
    }
}
