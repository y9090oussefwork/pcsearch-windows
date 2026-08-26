using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace PCSearch.Infrastructure.Logging;

public sealed class JsonFileLoggerProvider : ILoggerProvider
{
    private readonly object _sync = new();
    private readonly StreamWriter _writer;
    private readonly LogLevel _minimumLevel;
    private bool _disposed;

    public JsonFileLoggerProvider(string logPath, LogLevel minimumLevel = LogLevel.Information)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logPath);
        string fullPath = Path.GetFullPath(logPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        _writer = new StreamWriter(
            new FileStream(fullPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite),
            new UTF8Encoding(false))
        {
            AutoFlush = true,
        };
        _minimumLevel = minimumLevel;
    }

    public ILogger CreateLogger(string categoryName) => new JsonFileLogger(this, categoryName);

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _writer.Dispose();
        }
    }

    private void Write(string category, LogLevel level, EventId eventId, string message, Exception? exception, object? state)
    {
        if (level < _minimumLevel)
        {
            return;
        }

        var properties = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["timestampUtc"] = DateTime.UtcNow,
            ["level"] = level.ToString(),
            ["category"] = category,
            ["eventId"] = eventId.Id,
            ["message"] = message,
        };

        if (state is IEnumerable<KeyValuePair<string, object?>> structuredState)
        {
            foreach (KeyValuePair<string, object?> item in structuredState)
            {
                if (item.Key != "{OriginalFormat}")
                {
                    properties[item.Key] = item.Value;
                }
            }
        }

        if (exception is not null)
        {
            properties["exception"] = exception.ToString();
        }

        string json = JsonSerializer.Serialize(properties);
        lock (_sync)
        {
            if (!_disposed)
            {
                _writer.WriteLine(json);
            }
        }
    }

    private sealed class JsonFileLogger(JsonFileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= provider._minimumLevel;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                provider.Write(category, logLevel, eventId, formatter(state, exception), exception, state);
            }
        }
    }

    private sealed class NullScope : IDisposable
    {
        public static NullScope Instance { get; } = new();
        public void Dispose() { }
    }
}
