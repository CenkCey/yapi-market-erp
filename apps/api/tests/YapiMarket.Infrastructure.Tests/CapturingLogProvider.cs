using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>Captures every log line (message, exception and structured values) of every category.</summary>
internal sealed class CapturingLogProvider : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public ILogger CreateLogger(string categoryName) => new CapturingLog(categoryName, Lines);

    public void Dispose()
    {
    }

    private sealed class CapturingLog(string category, ConcurrentQueue<string> lines) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lines.Enqueue($"{category}|{logLevel}|event={eventId.Id}|{formatter(state, exception)}|{exception}");
            if (state is IEnumerable<KeyValuePair<string, object?>> structured)
            {
                foreach (var kv in structured)
                {
                    lines.Enqueue($"{category}|{kv.Key}={kv.Value}");
                }
            }
        }
    }
}
