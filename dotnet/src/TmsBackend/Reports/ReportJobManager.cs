using System.Threading.Channels;
using TmsBackend.Update;

namespace TmsBackend.Reports;

public sealed record ReportJobOptions
{
    public string Directory { get; init; } = "reports";
    public string LogoPath { get; init; } = "assets/logo.png";
    public int MaxRows { get; init; } = 100_000;
    /// <summary>How many jobs may wait behind the running one.</summary>
    public int QueueLength { get; init; } = 10;
    public TimeSpan TimeToLive { get; init; } = TimeSpan.FromHours(24);
}

/// <summary>Queues Report Jobs, runs them one at a time and expires their files (internal/reports/jobs.go).</summary>
public sealed class ReportJobManager(
    IReportSourceFactory sources,
    ReportJobOptions options,
    TimeProvider time,
    ILogger<ReportJobManager> logger) : BackgroundService, IBusyCheck
{
    private readonly Channel<string> _queue = Channel.CreateBounded<string>(options.QueueLength);
    private readonly Dictionary<string, ReportJob> _jobs = [];
    private readonly Lock _lock = new();

    private DateTime Now => time.GetLocalNow().DateTime;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        // Done before the server accepts requests, so no new job's file is swept away.
        try
        {
            Directory.CreateDirectory(options.Directory);
            foreach (var file in Directory.EnumerateFiles(options.Directory))
            {
                if (file.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) || file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    File.Delete(file);
            }
            ReportAssets.EnsureLogoFile(options.LogoPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogError("report - could not prepare {Dir} / {Logo}: {Error}", options.Directory, options.LogoPath, e.Message);
        }
        return base.StartAsync(cancellationToken);
    }

    /// <summary>Enqueues a job, or returns null when the queue is full.</summary>
    public ReportJob? Submit(ReportParams parameters)
    {
        var job = new ReportJob { Id = Guid.NewGuid().ToString(), CreatedAt = Now, Params = parameters };
        lock (_lock)
        {
            if (!_queue.Writer.TryWrite(job.Id))
                return null;
            _jobs[job.Id] = job;
        }
        return job;
    }

    /// <summary>True while any job is queued or running; an update must not restart the app then.</summary>
    public bool Busy
    {
        get
        {
            lock (_lock)
                return _jobs.Values.Any(j => j.Status is ReportStatus.Queued or ReportStatus.Running);
        }
    }

    public ReportJob? Get(string id)
    {
        lock (_lock)
            return _jobs.GetValueOrDefault(id);
    }

    /// <summary>Discards finished jobs older than the time to live as of <paramref name="now"/>, with their files.</summary>
    public void Cleanup(DateTime now)
    {
        lock (_lock)
        {
            foreach (var (id, job) in _jobs.ToList())
            {
                if (job.FinishedAt is not { } finished || now - finished < options.TimeToLive)
                    continue;
                if (job.FilePath != null)
                    TryDelete(job.FilePath);
                _jobs.Remove(id);
            }
        }
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Task.Run(() => WorkAsync(stoppingToken), stoppingToken), SweepAsync(stoppingToken));

    private async Task WorkAsync(CancellationToken ct)
    {
        await foreach (var id in _queue.Reader.ReadAllAsync(ct))
            await RunAsync(id, ct);
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1), time);
        while (await timer.WaitForNextTickAsync(ct))
            Cleanup(Now);
    }

    private void Update(string id, Func<ReportJob, ReportJob> change)
    {
        lock (_lock)
        {
            if (_jobs.TryGetValue(id, out var job))
                _jobs[id] = change(job);
        }
    }

    private async Task RunAsync(string id, CancellationToken ct)
    {
        Update(id, j => j with { Status = ReportStatus.Running });
        if (Get(id) is not { } job)
            return;

        var path = Path.Combine(options.Directory, id + ".pdf");
        var tmp = path + ".tmp";
        try
        {
            using var source = await sources.OpenAsync(job.Params, ct);
            var total = source.Total;
            if (total > options.MaxRows)
            {
                throw new TooManyRowsException(
                    $"report exceeds the maximum number of rows: {total} rows found, limit is {options.MaxRows} — narrow the date range or select fewer devices");
            }

            long read = 0;
            ReportRow? Next()
            {
                ct.ThrowIfCancellationRequested();
                var row = source.Next();
                if (row != null && ++read % 1000 == 0 && total > 0)
                {
                    var percent = (int)Math.Min(99, read * 99 / total);
                    Update(id, j => j with { Progress = percent });
                }
                return row;
            }

            ReportResult result;
            await using (var file = File.Create(tmp))
            {
                result = ReportPdf.Write(file, job.Params.StartDate, job.Params.EndDate, Next, options.MaxRows,
                    ReportAssets.LoadLogo(options.LogoPath));
            }
            File.Move(tmp, path, overwrite: true);

            Update(id, j => j with
            {
                Status = ReportStatus.Done, Progress = 100, Rows = result.Rows, Pages = result.Pages,
                FilePath = path, FinishedAt = Now,
            });
        }
        catch (Exception e)
        {
            // Any failure belongs to this job; the worker carries on with the next.
            TryDelete(tmp);
            logger.LogError("report job {Id} failed: {Error}", id, e.Message);
            Update(id, j => j with { Status = ReportStatus.Failed, Error = e.Message, FinishedAt = Now });
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("report - could not delete {Path}: {Error}", path, e.Message);
        }
    }
}
