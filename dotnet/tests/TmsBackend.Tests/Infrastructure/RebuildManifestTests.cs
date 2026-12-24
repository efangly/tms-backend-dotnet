using TmsBackend.Infrastructure;
using TmsBackend.Services;
using TmsBackend.Models;
using TmsBackend.Tests.Services;

namespace TmsBackend.Tests.Infrastructure;

public sealed class RebuildManifestTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;

    public void Dispose() => Directory.Delete(_dir, true);

    private Task<string> WriteAsync(string day) => ArchiveService.WriteArchiveFileAsync(
        _dir, "temp_log", day, [new TempLog { MachineIP = "10.0.0.1", ProbeNo = 1, InsertTime = new DateTime(2026, 8, 27) }], CancellationToken.None);

    [Fact]
    public async Task RecordsValidFilesAndSkipsExistingUnlessForced()
    {
        var path = await WriteAsync("2026-08-27");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(path)!, "temp_log_2026-08-28.json"), "[]");
        var repo = new FakeArchiveRepository();

        var dry = await RebuildManifestCommand.RebuildAsync(_dir, repo, dryRun: true, force: false, _ => { });
        Assert.Equal(new RebuildSummary(2, 1, 0, 1), dry);
        Assert.False(await repo.ManifestExistsAsync("2026-08-27"));

        var first = await RebuildManifestCommand.RebuildAsync(_dir, repo, dryRun: false, force: false, _ => { });
        Assert.Equal(new RebuildSummary(2, 1, 0, 1), first);
        var manifest = Assert.Single(await repo.ListManifestsAsync(null, null));
        Assert.Equal(path, manifest.FilePath);
        Assert.Equal(1, manifest.RowCount);
        Assert.Equal(0, manifest.ArchivedAt.Ticks % TimeSpan.TicksPerSecond);

        Assert.Equal(1, (await RebuildManifestCommand.RebuildAsync(_dir, repo, false, false, _ => { })).AlreadyPresent);
        Assert.Equal(1, (await RebuildManifestCommand.RebuildAsync(_dir, repo, false, true, _ => { })).Written);
    }
}
