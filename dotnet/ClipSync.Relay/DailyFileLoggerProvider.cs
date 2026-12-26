using ClipSync.Protocol.Diagnostics;

namespace ClipSync.Relay;

public sealed class DailyFileLoggerProvider : ILoggerProvider
{
    private readonly DailyFileLogger _fileLogger;

    public DailyFileLoggerProvider(string logDirectory)
    {
        _fileLogger = new DailyFileLogger(logDirectory, filePrefix: "clipsync-relay");
    }

    public ILogger CreateLogger(string categoryName) => new CategoryLogger(_fileLogger, ShortCategory(categoryName));

    public void Dispose() => _fileLogger.Dispose();

    private static string ShortCategory(string category)
    {
        var idx = category.LastIndexOf('.');
        return idx >= 0 && idx + 1 < category.Length ? category[(idx + 1)..] : category;
    }

    private sealed class CategoryLogger(DailyFileLogger fileLogger, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var msg = formatter(state, exception);
            var levelText = logLevel switch
            {
                LogLevel.Trace => "TRACE",
                LogLevel.Debug => "DEBUG",
                LogLevel.Information => "INFO",
                LogLevel.Warning => "WARN",
                LogLevel.Error => "ERROR",
                LogLevel.Critical => "FATAL",
                _ => "INFO"
            };
            fileLogger.Write(levelText, category, msg, exception);
        }
    }
}
