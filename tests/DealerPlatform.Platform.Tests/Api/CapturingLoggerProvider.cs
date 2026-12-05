using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace DealerPlatform.Platform.Tests.Api;

/// <summary>One captured log entry: the rendered message, the structured values and every scope value active at the time.</summary>
public sealed record CapturedLog(string Category, LogLevel Level, string Message, string? Exception, IReadOnlyList<KeyValuePair<string, object?>> Values, IReadOnlyList<KeyValuePair<string, object?>> Scopes)
{
    /// <summary>Everything a log sink could see, as text.</summary>
    public string AllText => string.Join(" | ", new[] { Category, Message, Exception ?? "" }
        .Concat(Values.Select(v => $"{v.Key}={v.Value}"))
        .Concat(Scopes.Select(v => $"{v.Key}={v.Value}")));

    public object? Scope(string key) => Scopes.LastOrDefault(s => s.Key == key).Value;
}

/// <summary>Keeps every log entry the host writes, with scopes, so tests can check what reaches the logs.</summary>
public sealed class CapturingLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private readonly ConcurrentQueue<CapturedLog> _entries = new();
    private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

    public IReadOnlyList<CapturedLog> Entries => [.. _entries];

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose() { }

    private sealed class Logger(CapturingLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => owner._scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = state is IEnumerable<KeyValuePair<string, object?>> kv ? kv.ToList() : [];
            var scopes = new List<KeyValuePair<string, object?>>();
            owner._scopes.ForEachScope((scope, list) =>
            {
                if (scope is IEnumerable<KeyValuePair<string, object?>> pairs) list.AddRange(pairs);
                else if (scope is not null) list.Add(new("Scope", scope.ToString()));
            }, scopes);
            owner._entries.Enqueue(new CapturedLog(category, logLevel, formatter(state, exception), exception?.ToString(), values, scopes));
        }
    }
}
