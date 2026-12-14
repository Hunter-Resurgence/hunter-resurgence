using Microsoft.Extensions.Logging;

namespace Resurgence.Tests.LauncherApp;

/// <summary>A logger that keeps every line, for tests that check what the launcher logs.</summary>
internal sealed class LogLines : ILogger
{
    public List<string> Seen { get; } = [];
    public List<LogLevel> Levels { get; } = [];  // the level of each line of Seen: the launcher's log drops anything below Information
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        var line = formatter(state, exception);
        // the bridge logs from its watch and from the connect read's thread at once: an unlocked List.Add loses a line (the flaky "connect result was not read" assertion)
        lock (Levels)
        {
            Levels.Add(logLevel);
            Seen.Add(line);
        }
    }
}
