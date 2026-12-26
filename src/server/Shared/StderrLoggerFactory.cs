using Microsoft.Extensions.Logging;

namespace Sherlock.MCP.Server.Shared;

// Minimal stderr-only ILoggerFactory that avoids loading Microsoft.Extensions.Logging.Console,
// Configuration, and background console-logger threads during MCP server startup.
internal sealed class StderrLoggerFactory : ILoggerFactory
{
    private const string LogLevelEnvironmentVariable = "SHERLOCK_LOG_LEVEL";

    private readonly LogLevel _minimumLevel;
    private readonly Lock _writeLock = new();

    public StderrLoggerFactory(LogLevel? minimumLevel = null)
    {
        _minimumLevel = minimumLevel ?? ResolveMinimumLevel();
    }

    public ILogger CreateLogger(string categoryName) =>
        new StderrLogger(categoryName, _minimumLevel, _writeLock);

    public ILogger<T> CreateLogger<T>() =>
        new StderrLogger<T>(_minimumLevel, _writeLock);

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public void Dispose()
    {
    }

    private static LogLevel ResolveMinimumLevel()
    {
        var configured = Environment.GetEnvironmentVariable(LogLevelEnvironmentVariable);
        return !string.IsNullOrWhiteSpace(configured)
            && Enum.TryParse<LogLevel>(configured.Trim(), ignoreCase: true, out var parsed)
            && Enum.IsDefined(parsed)
            ? parsed
            : LogLevel.Warning;
    }

    private class StderrLogger(string categoryName, LogLevel minimumLevel, Lock writeLock) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel != LogLevel.None && logLevel >= minimumLevel;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;

            var message = formatter(state, exception);
            var level = logLevel switch
            {
                LogLevel.Trace => "trce",
                LogLevel.Debug => "dbug",
                LogLevel.Information => "info",
                LogLevel.Warning => "warn",
                LogLevel.Error => "fail",
                LogLevel.Critical => "crit",
                _ => "info"
            };

            lock (writeLock)
            {
                Console.Error.WriteLine($"{level}: {categoryName}[{eventId.Id}] {message}");
                if (exception is not null)
                    Console.Error.WriteLine(exception);
            }
        }
    }

    private sealed class StderrLogger<T>(LogLevel minimumLevel, Lock writeLock)
        : StderrLogger(typeof(T).FullName ?? typeof(T).Name, minimumLevel, writeLock), ILogger<T>;
}
