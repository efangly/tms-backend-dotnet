using System.Text;
using TmsBackend.Reports;

namespace TmsBackend.Tests.Reports;

/// <summary>Port of internal/reports/*_test.go and report_merge_test.go.</summary>
public sealed class ReportPdfTests
{
    private static (ReportResult Result, byte[] Pdf) Write(IReadOnlyList<ReportRow> rows, int maxRows = 0, byte[]? logo = null)
    {
        using var output = new MemoryStream();
        var source = new ListReportSource(rows);
        var result = ReportPdf.Write(output, "2026-11-05", "2026-11-06", source.Next, maxRows, logo);
        return (result, output.ToArray());
    }

    private static bool HasImage(byte[] pdf)
    {
        var text = Encoding.Latin1.GetString(pdf);
        return text.Contains("/Subtype/Image") || text.Contains("/Subtype /Image");
    }

    [Fact]
    public void ProducesPaginatedPdf()
    {
        var (result, pdf) = Write(ReportRows.Make(300));
        Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(pdf, 0, 5));
        Assert.Equal(300, result.Rows);
        Assert.InRange(result.Pages, 2, 20);
    }

    [Fact]
    public void EmptyReportIsOnePage_AndNullTempIsAllowed()
    {
        var (empty, _) = Write([]);
        Assert.Equal(new ReportResult(0, 1), empty);
        var (one, _) = Write([new ReportRow("10.0.0.1", 2, "", null, DateTime.Now)]);
        Assert.Equal(1, one.Rows);
    }

    [Fact]
    public void RowLimit()
    {
        Assert.Throws<TooManyRowsException>(() => Write(ReportRows.Make(11), maxRows: 10));
        Assert.Equal(10, Write(ReportRows.Make(10), maxRows: 10).Result.Rows);
    }

    [Fact]
    public void LogoIsEmbeddedOnlyWhenValid()
    {
        Assert.True(HasImage(Write(ReportRows.Make(5), logo: ReportAssets.DefaultLogo).Pdf));
        Assert.False(HasImage(Write(ReportRows.Make(5)).Pdf));
        Assert.False(HasImage(Write(ReportRows.Make(5), logo: Encoding.ASCII.GetBytes("corrupt image")).Pdf));
        // Right signature, broken body: skipped, not a failed report.
        Assert.False(HasImage(Write(ReportRows.Make(5), logo: [0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4, 5]).Pdf));
    }

    [Theory]
    [InlineData("ตั้งแต่", "ตังแต่", new[] { "ตั" })]
    [InlineData("ชื่อเครื่อง", "ชือเครือง", new[] { "ชื", "ชือเครื" })]
    [InlineData("ค่า", "ค่า", new string[0])]
    [InlineData("ที่", "ที", new[] { "ที" })]
    [InlineData("Prob No.", "Prob No.", new string[0])]
    [InlineData("", "", new string[0])]
    public void SplitsStackedToneMarks(string input, string stripped, string[] prefixes)
    {
        var (got, marks) = ThaiText.SplitStackedMarks(input);
        Assert.Equal(stripped, got);
        Assert.Equal(prefixes, marks.Select(m => m.Before).ToArray());
    }

    [Fact]
    public void MergedSourceKeepsIpProbeTimeOrder()
    {
        static ReportRow At(string ip, int probe, int hour) => new(ip, probe, "", null, new DateTime(2026, 1, 1, hour, 0, 0));
        using var merged = new MergedReportSource(
            new ListReportSource([At("10.0.0.1", 1, 10), At("10.0.0.2", 1, 10)]),
            new ListReportSource([At("10.0.0.1", 1, 1), At("10.0.0.1", 2, 1), At("10.0.0.2", 1, 2)]));
        Assert.Equal(5, merged.Total);

        var got = new List<(string, int, int)>();
        while (merged.Next() is { } row)
            got.Add((row.Ip, row.ProbeNo, row.Time.Hour));
        Assert.Equal(
            [("10.0.0.1", 1, 1), ("10.0.0.1", 1, 10), ("10.0.0.1", 2, 1), ("10.0.0.2", 1, 2), ("10.0.0.2", 1, 10)],
            got);
    }

    [Fact]
    public void LogoFileIsSeededButNeverOverwritten_AndLoadFallsBack()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var path = Path.Combine(dir, "assets", "logo.png");
            Assert.Equal(ReportAssets.DefaultLogo, ReportAssets.LoadLogo(path));
            ReportAssets.EnsureLogoFile(path);
            Assert.Equal(ReportAssets.DefaultLogo, File.ReadAllBytes(path));

            var custom = Encoding.ASCII.GetBytes("customer logo");
            File.WriteAllBytes(path, custom);
            ReportAssets.EnsureLogoFile(path);
            Assert.Equal(custom, ReportAssets.LoadLogo(path));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}

public sealed class ReportJobManagerTests : IAsyncLifetime
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly FakeReportSourceFactory _sources = new();
    private readonly List<ReportJobManager> _managers = [];

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        foreach (var m in _managers)
            await m.StopAsync(CancellationToken.None);
        Directory.Delete(_dir, true);
    }

    private async Task<ReportJobManager> StartAsync(int maxRows = 100_000, int queueLength = 10)
    {
        var manager = ReportRows.Manager(_sources, new ReportJobOptions
        {
            Directory = Path.Combine(_dir, "reports"),
            LogoPath = Path.Combine(_dir, "assets", "logo.png"),
            MaxRows = maxRows,
            QueueLength = queueLength,
            TimeToLive = TimeSpan.FromHours(1),
        });
        await manager.StartAsync(CancellationToken.None);
        _managers.Add(manager);
        return manager;
    }

    private static ReportParams Params => new("2026-11-05", "2026-11-06", "");

    [Fact]
    public async Task JobCompletes_AndExpiresAfterTtl()
    {
        var manager = await StartAsync();
        var job = manager.Submit(Params)!;
        var done = await ReportRows.WaitForAsync(manager, job.Id, ReportStatus.Done);
        Assert.Equal(100, done.Progress);
        Assert.Equal(3, done.Rows);
        Assert.True(new FileInfo(done.FilePath!).Length > 0);

        manager.Cleanup(DateTime.Now.AddMinutes(30));
        Assert.NotNull(manager.Get(job.Id));
        manager.Cleanup(DateTime.Now.AddHours(2));
        Assert.Null(manager.Get(job.Id));
        Assert.False(File.Exists(done.FilePath));
    }

    [Fact]
    public async Task RowLimitFailsTheJob()
    {
        _sources.Open = _ => new ListReportSource(ReportRows.Make(20));
        var manager = await StartAsync(maxRows: 10);
        var job = await ReportRows.WaitForAsync(manager, manager.Submit(Params)!.Id, ReportStatus.Failed);
        Assert.Contains("20 rows found, limit is 10", job.Error);
        Assert.Null(job.FilePath);
    }

    [Fact]
    public async Task SourceErrorFailsTheJob_AndLeavesNoFile()
    {
        _sources.Open = _ => new ListReportSource(ReportRows.Make(5)) { Error = new IOException("db down") };
        var manager = await StartAsync();
        var job = await ReportRows.WaitForAsync(manager, manager.Submit(Params)!.Id, ReportStatus.Failed);
        Assert.Equal("db down", job.Error);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_dir, "reports")));
    }

    [Fact]
    public async Task RunsOneAtATime_RejectsWhenFull_AndReportsBusy()
    {
        using var gate = new ManualResetEventSlim();
        int running = 0, most = 0;
        _sources.Open = _ =>
        {
            most = Math.Max(most, Interlocked.Increment(ref running));
            return new ListReportSource(ReportRows.Make(1)) { Gate = gate, OnDispose = () => Interlocked.Decrement(ref running) };
        };
        var manager = await StartAsync(queueLength: 2);
        Assert.False(manager.Busy);

        var first = manager.Submit(Params)!;
        await ReportRows.WaitForAsync(manager, first.Id, ReportStatus.Running);
        var second = manager.Submit(Params)!;
        var third = manager.Submit(Params)!;
        Assert.Null(manager.Submit(Params));
        Assert.True(manager.Busy);

        gate.Set();
        foreach (var job in new[] { first, second, third })
            await ReportRows.WaitForAsync(manager, job.Id, ReportStatus.Done);
        Assert.Equal(1, most);
        Assert.False(manager.Busy);
    }

    [Fact]
    public async Task StartRemovesFilesLeftByAPreviousRun()
    {
        var reports = Directory.CreateDirectory(Path.Combine(_dir, "reports")).FullName;
        var stale = Path.Combine(reports, "old.pdf");
        File.WriteAllText(stale, "x");
        await StartAsync();
        Assert.False(File.Exists(stale));
    }
}
