using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using TmsBackend.Config;
using TmsBackend.Data;
using TmsBackend.Json;
using TmsBackend.Models;
using TmsBackend.Services;

namespace TmsBackend.Infrastructure;

public sealed record RebuildSummary(int Found, int Written, int AlreadyPresent, int Invalid);

/// <summary>
/// `tms-backend.exe rebuild-manifest [--dry-run] [--force]`: recreates
/// archive_manifest rows from the archive files already under ARCHIVE_DIR, for
/// when the table was lost or emptied (script/rebuild_manifest). It only writes
/// archive_manifest; temp_log and the files are left alone. Existing rows are
/// kept unless --force. ARCHIVE_DIR must be what the service used, because the
/// manifest stores file_path built from it.
/// </summary>
public static partial class RebuildManifestCommand
{
    [GeneratedRegex(@"^temp_log_(\d{4}-\d{2}-\d{2})\.json$")]
    private static partial Regex FileName();

    public static async Task<int> RunAsync(string[] args, AppOptions options)
    {
        var flags = args.Skip(1).ToList();
        if (flags.Any(f => f is not ("--dry-run" or "--force")))
        {
            Console.Error.WriteLine("usage: tms-backend rebuild-manifest [--dry-run] [--force]");
            return 2;
        }
        await using var db = new Db(options);
        try
        {
            var s = await RebuildAsync(options.ArchiveDir, new ArchiveRepository(db),
                flags.Contains("--dry-run"), flags.Contains("--force"), Console.WriteLine);
            Console.WriteLine($"done: found={s.Found} written={s.Written} already-present={s.AlreadyPresent} skipped/invalid={s.Invalid}");
            return s.Invalid == 0 ? 0 : 1;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"ERROR: {e.Message}");
            return 1;
        }
    }

    internal static async Task<RebuildSummary> RebuildAsync(
        string archiveDir, IArchiveRepository repo, bool dryRun, bool force, Action<string> log, CancellationToken ct = default)
    {
        var root = ArchiveService.GoCleanPath(Path.Join(archiveDir, ArchiveRepository.SourceTable));
        if (!Directory.Exists(root))
            throw new DirectoryNotFoundException($"archive directory {root} not found");

        int found = 0, written = 0, present = 0, invalid = 0;
        foreach (var path in Directory.EnumerateFiles(root, "*.json", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            if (FileName().Match(Path.GetFileName(path)) is not { Success: true } match)
                continue;
            found++;
            var day = match.Groups[1].Value;
            if (!DateTime.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                log($"SKIP {path}: bad date in file name");
                invalid++;
                continue;
            }
            // Must live at {root}/{yyyy}/{MM}/ so file_path matches what the archiver writes.
            var expected = Path.Join(root, date.ToString("yyyy", CultureInfo.InvariantCulture), date.ToString("MM", CultureInfo.InvariantCulture));
            if (!string.Equals(Path.GetFullPath(Path.GetDirectoryName(path)!), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase))
            {
                log($"SKIP {path}: expected under {expected}");
                invalid++;
                continue;
            }

            try
            {
                List<TempLog>? rows;
                await using (var stream = File.OpenRead(path))
                    rows = await JsonSerializer.DeserializeAsync<List<TempLog>>(stream, GoJson.Options, ct);
                if (rows is not { Count: > 0 })
                {
                    log($"SKIP {path}: file has 0 rows");
                    invalid++;
                    continue;
                }

                var modified = ThaiTime.From(File.GetLastWriteTimeUtc(path));
                var manifest = new ArchiveManifest
                {
                    SourceTable = ArchiveRepository.SourceTable,
                    PeriodDate = day,
                    FilePath = path,
                    RowCount = rows.Count,
                    ArchivedAt = modified.AddTicks(-(modified.Ticks % TimeSpan.TicksPerSecond)),
                };
                if (dryRun)
                {
                    log($"WOULD UPSERT {day} rows={manifest.RowCount} file={path}");
                    written++;
                }
                else if (!force && await repo.ManifestExistsAsync(day, ct))
                {
                    present++;
                }
                else
                {
                    await repo.CommitDayAsync(ArchiveRepository.SourceTable, day, deleteRows: false, manifest, ct);
                    written++;
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log($"FAIL {path}: {e.Message}");
                invalid++;
            }
        }
        return new RebuildSummary(found, written, present, invalid);
    }
}
