using Microsoft.Extensions.Logging.Abstractions;
using TmsBackend.Reports;

namespace TmsBackend.Tests.Reports;

internal sealed class ListReportSource(IReadOnlyList<ReportRow> rows) : IPeekableReportSource
{
    private int _i;

    /// <summary>When set, <see cref="Next"/> blocks until it is released.</summary>
    public ManualResetEventSlim? Gate { get; init; }
    public Exception? Error { get; init; }
    public Action? OnDispose { get; init; }

    public long Total => rows.Count;

    public ReportRow? Peek() => _i < rows.Count ? rows[_i] : null;

    public ReportRow? Next()
    {
        Gate?.Wait(TimeSpan.FromSeconds(10));
        if (Error != null)
            throw Error;
        var row = Peek();
        if (row != null)
            _i++;
        return row;
    }

    public void Dispose() => OnDispose?.Invoke();
}

internal sealed class FakeReportSourceFactory : IReportSourceFactory
{
    public Func<ReportParams, IReportSource> Open { get; set; } = _ => new ListReportSource(ReportRows.Make(3));

    public Task<IReportSource> OpenAsync(ReportParams parameters, CancellationToken ct) => Task.FromResult(Open(parameters));
}

internal static class ReportRows
{
    public static List<ReportRow> Make(int count)
    {
        var start = new DateTime(2026, 11, 5);
        return Enumerable.Range(0, count)
            .Select(i => new ReportRow("192.168.1.111", 1, "ตู้เย็นห้องยา", 28.5, start.AddMinutes(5 * i)))
            .ToList();
    }

    public static ReportJobManager Manager(IReportSourceFactory factory, ReportJobOptions options) =>
        new(factory, options, TimeProvider.System, NullLogger<ReportJobManager>.Instance);

    public static async Task<ReportJob> WaitForAsync(ReportJobManager manager, string id, string status)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (manager.Get(id) is { } job && job.Status == status)
                return job;
            await Task.Delay(5);
        }
        throw new TimeoutException($"job never reached {status}; now {manager.Get(id)}");
    }
}
