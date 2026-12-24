using Microsoft.Extensions.Logging;
using TmsBackend.Logging;

namespace TmsBackend.Tests.Logging;

public class FileLoggerProviderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private DateTime _now = new(2026, 2, 2, 10, 30, 45);

    public void Dispose() => Directory.Delete(_dir, true);

    private FileLoggerProvider Errors() => new(_dir, "error", LogLevel.Error, now: () => _now);

    private string[] Names() => Directory.GetFiles(_dir).Select(f => Path.GetFileName(f)).Order().ToArray();

    [Fact]
    public void Error_file_holds_only_errors()
    {
        using (var provider = Errors())
        {
            var logger = provider.CreateLogger("TmsBackend.Services.PollingService");
            logger.LogInformation("not written");
            logger.LogWarning("not written either");
            logger.LogError("pollAndSave - Failed to load devices: {Reason}", "connection refused");
        }

        var lines = File.ReadAllLines(Path.Combine(_dir, "error_2026-02-02.txt"));
        Assert.Equal(["[ERROR] 2026/02/02 10:30:45 PollingService: pollAndSave - Failed to load devices: connection refused"], lines);
    }

    [Fact]
    public void App_file_holds_information_and_up()
    {
        using (var provider = new FileLoggerProvider(_dir, "app", LogLevel.Information, now: () => _now))
        {
            var logger = provider.CreateLogger("Test");
            logger.LogDebug("no");
            logger.LogInformation("one");
            logger.LogWarning("two");
        }

        Assert.Equal(
            ["[INFO] 2026/02/02 10:30:45 Test: one", "[WARN] 2026/02/02 10:30:45 Test: two"],
            File.ReadAllLines(Path.Combine(_dir, "app_2026-02-02.txt")));
    }

    [Fact]
    public void Rotates_daily_and_deletes_only_its_own_expired_files()
    {
        foreach (var name in new[] { "error_2025-12-01.txt", "app_2025-12-01.txt", "keep.txt" })
        {
            var path = Path.Combine(_dir, name);
            File.WriteAllText(path, "old");
            File.SetLastWriteTime(path, new DateTime(2025, 12, 1));
        }

        _now = new DateTime(2026, 2, 2, 23, 59, 59);
        using (var provider = Errors())
        {
            var logger = provider.CreateLogger("Test");
            logger.LogError("day one");
            _now = _now.AddSeconds(1);
            logger.LogError("day two");
        }

        Assert.Equal(["app_2025-12-01.txt", "error_2026-02-02.txt", "error_2026-02-03.txt", "keep.txt"], Names());
        Assert.Contains("day two", File.ReadAllText(Path.Combine(_dir, "error_2026-02-03.txt")));
    }

    [Fact]
    public void Full_files_become_parts_and_only_the_newest_are_kept()
    {
        using (var provider = new FileLoggerProvider(_dir, "app", LogLevel.Information, maxBytes: 1, now: () => _now))
        {
            var logger = provider.CreateLogger("Test");
            for (var i = 1; i <= 7; i++)
                logger.LogInformation("line {N}", i);
        }

        // Every write fills a file; the current one is recreated on the next write.
        Assert.Equal(["app_2026-02-02.1.txt", "app_2026-02-02.2.txt", "app_2026-02-02.3.txt", "app_2026-02-02.4.txt"], Names());
        Assert.Contains("line 7", File.ReadAllText(Path.Combine(_dir, "app_2026-02-02.1.txt")));
        Assert.Contains("line 4", File.ReadAllText(Path.Combine(_dir, "app_2026-02-02.4.txt")));
    }
}
