using System.Collections.Concurrent;
using System.Globalization;

namespace TmsBackend.Logging;

/// <summary>
/// Writes log entries at or above a level to {prefix}_YYYY-MM-DD.txt, one file
/// per day. "error" holds Error+ with the names and line shape of
/// internal/utils/logger.go; "app" holds everything from Information up, which
/// is how a service without a console is followed.
/// A file that reaches <c>maxBytes</c> is moved to {prefix}_DATE.1.txt (then .2,
/// ...); only the last few parts of a day are kept, so a log storm cannot fill
/// the disk. Files older than the retention period are deleted on rotation.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    public const int PartsPerDay = 5;

    private readonly string _dir;
    private readonly string _prefix;
    private readonly LogLevel _minLevel;
    private readonly TimeSpan _retention;
    private readonly long _maxBytes;
    private readonly Func<DateTime> _now;
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new();
    private readonly Lock _lock = new();
    private StreamWriter? _writer;
    private string _currentDate = "";

    public FileLoggerProvider(string dir, string prefix, LogLevel minLevel, int retentionDays = 30,
        long maxBytes = 100 * 1024 * 1024, Func<DateTime>? now = null)
    {
        _dir = dir;
        _prefix = prefix;
        _minLevel = minLevel;
        _retention = TimeSpan.FromDays(retentionDays);
        _maxBytes = maxBytes;
        _now = now ?? (() => DateTime.Now);
    }

    public ILogger CreateLogger(string categoryName) =>
        _loggers.GetOrAdd(categoryName, name => new FileLogger(this, name));

    private void Write(string category, LogLevel level, string message, Exception? exception)
    {
        var now = _now();
        // Go: "[ERROR] 2026/02/02 10:30:45 logger.go:54: msg" — category stands in for file:line.
        var line = string.Create(CultureInfo.InvariantCulture,
            $"[{Tag(level)}] {now:yyyy/MM/dd HH:mm:ss} {ShortCategory(category)}: {message}");
        if (exception != null)
            line += Environment.NewLine + exception;

        lock (_lock)
        {
            try
            {
                EnsureFile(now);
                _writer!.WriteLine(line);
                _writer.Flush();
                if (_writer.BaseStream.Length >= _maxBytes)
                    RollPart();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Never let logging take the app down.
            }
        }
    }

    private static string Tag(LogLevel level) => level switch
    {
        LogLevel.Critical => "CRITICAL",
        LogLevel.Error => "ERROR",
        LogLevel.Warning => "WARN",
        _ => "INFO",
    };

    private string PathFor(string date, int part = 0) =>
        Path.Combine(_dir, part == 0 ? $"{_prefix}_{date}.txt" : $"{_prefix}_{date}.{part}.txt");

    private void EnsureFile(DateTime now)
    {
        var today = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (_writer != null && _currentDate == today)
            return;

        Close();
        Directory.CreateDirectory(_dir);
        // Only runs when rotating to a new day or part, so this stays cheap.
        CleanupOldLogs(now);

        // ReadWrite|Delete: the log can be tailed, and removed, while open.
        _writer = new StreamWriter(new FileStream(PathFor(today), FileMode.Append, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete));
        _currentDate = today;
    }

    // part 1 is the newest full file, PartsPerDay - 1 the oldest kept.
    private void RollPart()
    {
        var date = _currentDate;
        Close();
        File.Delete(PathFor(date, PartsPerDay - 1));
        for (var part = PartsPerDay - 2; part >= 0; part--)
        {
            if (File.Exists(PathFor(date, part)))
                File.Move(PathFor(date, part), PathFor(date, part + 1), overwrite: true);
        }
    }

    private void CleanupOldLogs(DateTime now)
    {
        var cutoff = now - _retention;
        foreach (var file in Directory.EnumerateFiles(_dir, $"{_prefix}_*.txt"))
        {
            try
            {
                if (File.GetLastWriteTime(file) < cutoff)
                    File.Delete(file);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Locked or already gone — try again on the next rotation.
            }
        }
    }

    private static string ShortCategory(string category)
    {
        var i = category.LastIndexOf('.');
        return i >= 0 ? category[(i + 1)..] : category;
    }

    private void Close()
    {
        _writer?.Dispose();
        _writer = null;
        _currentDate = "";
    }

    public void Dispose()
    {
        lock (_lock)
            Close();
    }

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= provider._minLevel && logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
                return;
            provider.Write(category, logLevel, formatter(state, exception), exception);
        }
    }
}
