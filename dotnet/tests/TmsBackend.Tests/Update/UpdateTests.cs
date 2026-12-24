using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using TmsBackend.Tests.Services;
using TmsBackend.Update;

namespace TmsBackend.Tests.Update;

public class UpdateRulesTests
{
    [Theory]
    [InlineData("3.1.2", true)]
    [InlineData("v3.0.0", true)]
    [InlineData("dev", false)]
    [InlineData("3.0.0-rc1", false)]
    [InlineData("3.0", false)]
    [InlineData("3.00.0", false)]
    [InlineData("3.0.-1", false)]
    public void ParsesOnlyPlainVersions(string text, bool ok) => Assert.Equal(ok, SemVer.TryParse(text, out _));

    [Theory]
    [InlineData("03:00-05:00", 2, 59, false)]
    [InlineData("03:00-05:00", 3, 0, true)]
    [InlineData("03:00-05:00", 5, 0, false)]
    [InlineData("23:00-02:00", 0, 30, true)]
    [InlineData("23:00-02:00", 12, 0, false)]
    [InlineData("always", 12, 0, true)]
    public void Window(string text, int hour, int minute, bool inside)
    {
        Assert.True(UpdateWindow.TryParse(text, out var window));
        Assert.Equal(inside, window.Contains(new DateTime(2026, 1, 1, hour, minute, 0)));
    }

    [Theory]
    [InlineData("3-5")]
    [InlineData("03:00")]
    [InlineData("03:00-03:00")]
    [InlineData("")]
    public void RejectsBadWindows(string text) => Assert.False(UpdateWindow.TryParse(text, out _));
}

/// <summary>A release list and its assets served from memory.</summary>
internal sealed class FakeGitHub : HttpMessageHandler
{
    public const string ListUrl = "http://fake/releases";
    public byte[] Exe { get; set; } = Encoding.ASCII.GetBytes("new exe");
    public string? Checksum { get; set; }
    public List<(string Tag, bool Prerelease, bool Complete)> Releases { get; } = [("v3.1.0", false, true)];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri!.ToString();
        HttpContent content = url switch
        {
            ListUrl => new StringContent("[" + string.Join(",", Releases.Select(r =>
                $$"""{"tag_name":"{{r.Tag}}","prerelease":{{(r.Prerelease ? "true" : "false")}},"assets":[{"name":"{{ReleaseClient.ExeAsset}}","browser_download_url":"http://fake/exe"}"""
                + (r.Complete ? $$""",{"name":"{{ReleaseClient.ChecksumsAsset}}","browser_download_url":"http://fake/sums"}""" : "")
                + "]}")) + "]"),
            "http://fake/exe" => new ByteArrayContent(Exe),
            "http://fake/sums" => new StringContent($"{Checksum ?? Convert.ToHexStringLower(SHA256.HashData(Exe))}  {ReleaseClient.ExeAsset}\n"),
            _ => throw new InvalidOperationException("unexpected " + url),
        };
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
    }
}

internal sealed class FakeLauncher : IUpdateLauncher
{
    public int Launches { get; private set; }
    public void Launch(UpdateFiles files, string serviceName) => Launches++;
}

internal sealed class FakeBusy : IBusyCheck
{
    public bool Busy { get; set; }
}

public sealed class UpdateServiceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly FakeGitHub _github = new();
    private readonly FakeLauncher _launcher = new();
    private readonly FakeBusy _busy = new();
    private readonly ManualTimeProvider _time = ManualTimeProvider.AtThai(2026, 12, 1, 12, 0);

    private UpdateFiles Files => new(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private UpdateService Service(string current = "3.0.0", string window = "always", bool prerelease = false)
    {
        Assert.True(UpdateWindow.TryParse(window, out var parsed));
        return new UpdateService(
            new UpdateSettings
            {
                InstallDirectory = _dir, CurrentVersion = current, ServiceName = "test",
                ListUrl = FakeGitHub.ListUrl, Window = parsed, IncludePrerelease = prerelease,
            },
            new ReleaseClient(new HttpClient(_github)), _launcher, [_busy], _time, NullLogger<UpdateService>.Instance);
    }

    [Fact]
    public async Task DownloadsVerifiesAndLaunches()
    {
        var service = Service();
        Assert.True(await service.RunCycleAsync(CancellationToken.None));
        Assert.Equal(1, _launcher.Launches);
        Assert.Equal(_github.Exe, File.ReadAllBytes(Files.NewExe));
        var state = UpdateState.Load(Files.State);
        Assert.True(state.Pending);
        Assert.Equal(("3.0.0", "3.1.0"), (state.From, state.To));
        Assert.Equal(UpdateStates.Applying, service.Status.State);
    }

    [Fact]
    public async Task PicksTheHighestCompleteV3Release_AndPrereleasesOnlyForPilots()
    {
        _github.Releases.Clear();
        _github.Releases.AddRange([("v2.9.0", false, true), ("v3.2.0", false, false), ("v3.1.0", false, true), ("v3.3.0", true, true), ("v3.0.5", false, true)]);

        var fleet = Service(window: "03:00-05:00");
        _ = fleet.RunCycleAsync(new CancellationTokenSource(TimeSpan.FromSeconds(2)).Token);
        await WaitForStateAsync(fleet, UpdateStates.Waiting);
        Assert.Equal("3.1.0", fleet.Status.Latest);

        var pilot = Service(prerelease: true);
        await pilot.RunCycleAsync(CancellationToken.None);
        Assert.Equal("3.3.0", pilot.Status.Latest);
    }

    [Theory]
    [InlineData("3.1.0")]
    [InlineData("4.0.0")]
    public async Task NothingToDoWhenNotNewer(string current)
    {
        var service = Service(current);
        Assert.False(await service.RunCycleAsync(CancellationToken.None));
        Assert.Equal(UpdateStates.UpToDate, service.Status.State);
        Assert.Equal(0, _launcher.Launches);
    }

    [Fact]
    public async Task BadChecksumLeavesNoFile()
    {
        _github.Checksum = new string('0', 64);
        var service = Service();
        Assert.False(await service.RunCycleAsync(CancellationToken.None));
        Assert.Equal(UpdateStates.Error, service.Status.State);
        Assert.Contains("checksum mismatch", service.Status.LastError);
        Assert.False(File.Exists(Files.NewExe));
        Assert.False(File.Exists(Files.NewExe + ".part"));
        Assert.Equal(0, _launcher.Launches);
    }

    [Fact]
    public async Task RolledBackVersionIsSkipped()
    {
        new UpdateState { Skip = ["3.1.0"] }.Save(Files.State);
        var service = Service();
        Assert.False(await service.RunCycleAsync(CancellationToken.None));
        Assert.Contains("rolled back", service.Status.Reason);
    }

    [Fact]
    public async Task WaitsForTheWindowUnlessToldToApplyNow()
    {
        var service = Service(window: "03:00-05:00");
        var cycle = service.RunCycleAsync(CancellationToken.None);
        await WaitForStateAsync(service, UpdateStates.Waiting);
        Assert.Equal(0, _launcher.Launches);

        service.CheckNow(applyNow: true);
        Assert.True(await cycle.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, _launcher.Launches);
    }

    [Fact]
    public async Task ApplyNowStillWaitsForRunningJobs()
    {
        _busy.Busy = true;
        var service = Service();
        var cycle = service.RunCycleAsync(CancellationToken.None);
        await WaitForStateAsync(service, UpdateStates.Waiting);
        service.CheckNow(applyNow: true);
        await Task.Delay(100);
        Assert.Equal(0, _launcher.Launches);

        _busy.Busy = false;
        service.CheckNow();
        Assert.True(await cycle.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void DevBuildsNeverUpdate() => Assert.False(Service("dev").Enabled);

    [Fact]
    public void HousekeepingLeavesARecentPendingUpdateAlone()
    {
        File.WriteAllText(Files.OldExe, "old");
        File.WriteAllText(Files.BadExe, "bad");
        new UpdateState { Pending = true, To = "3.1.0", StartedAt = _time.GetUtcNow() }.Save(Files.State);
        Service().Housekeep();
        Assert.True(File.Exists(Files.OldExe));

        new UpdateState { Pending = true, To = "3.1.0", StartedAt = _time.GetUtcNow().AddHours(-1) }.Save(Files.State);
        Service().Housekeep();
        Assert.False(File.Exists(Files.OldExe));
        Assert.True(File.Exists(Files.BadExe));
        Assert.False(UpdateState.Load(Files.State).Pending);
    }

    private static async Task WaitForStateAsync(UpdateService service, string state)
    {
        for (var i = 0; i < 1000 && service.Status.State != state; i++)
            await Task.Delay(5);
        Assert.Equal(state, service.Status.State);
    }
}

public sealed class ApplyUpdateTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    private readonly List<string> _log = [];

    private UpdateFiles Files => new(_dir);

    public ApplyUpdateTests()
    {
        File.WriteAllText(Files.Exe, "old");
        File.WriteAllText(Files.NewExe, "new");
        new UpdateState { Pending = true, From = "3.0.0", To = "3.1.0" }.Save(Files.State);
    }

    public void Dispose() => Directory.Delete(_dir, true);

    private sealed class FakeService(Action<string> onStart, string exe) : IServiceControl
    {
        public List<string> Calls { get; } = [];
        public void Stop() => Calls.Add("stop");
        public void Start()
        {
            var content = File.ReadAllText(exe);
            Calls.Add("start " + content);
            onStart(content);
        }
    }

    private bool Apply(IServiceControl service) =>
        ApplyUpdateCommand.Apply(Files, service, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(10), _log.Add);

    [Fact]
    public void HealthyNewVersionStays()
    {
        var service = new FakeService(_ => File.WriteAllText(Files.Marker, "3.1.0"), Files.Exe);
        Assert.True(Apply(service));
        Assert.Equal(["stop", "start new"], service.Calls);
        Assert.Equal("new", File.ReadAllText(Files.Exe));
        Assert.Equal("old", File.ReadAllText(Files.OldExe));
        Assert.False(UpdateState.Load(Files.State).Pending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnhealthyNewVersionIsRolledBackAndSkipped(bool startThrows)
    {
        var service = new FakeService(content =>
        {
            if (startThrows && content == "new")
                throw new InvalidOperationException("cannot start");
        }, Files.Exe);

        Assert.False(Apply(service));
        Assert.Equal("old", File.ReadAllText(Files.Exe));
        Assert.Equal("new", File.ReadAllText(Files.BadExe));
        Assert.Equal("start old", service.Calls[^1]);
        var state = UpdateState.Load(Files.State);
        Assert.False(state.Pending);
        Assert.Equal(["3.1.0"], state.Skip);
    }

    [Fact]
    public void NothingHappensWithoutAPendingUpdate()
    {
        new UpdateState().Save(Files.State);
        var service = new FakeService(_ => { }, Files.Exe);
        Assert.False(Apply(service));
        Assert.Empty(service.Calls);
    }

    [Fact]
    public void MarkHealthyOnlyConfirmsTheVersionBeingInstalled()
    {
        UpdateService.MarkHealthy(_dir, "3.0.0", NullLogger.Instance);
        Assert.False(File.Exists(Files.Marker));
        UpdateService.MarkHealthy(_dir, "3.1.0", NullLogger.Instance);
        Assert.Equal("3.1.0", File.ReadAllText(Files.Marker));
    }
}
