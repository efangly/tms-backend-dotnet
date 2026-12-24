using System.Data;
using System.Globalization;
using Dapper;
using TmsBackend.Data;
using TmsBackend.Infrastructure;
using TmsBackend.Models;
using TmsBackend.Services;

namespace TmsBackend.Reports;

/// <summary>A source that can be looked ahead, so two ordered streams can be merged.</summary>
internal interface IPeekableReportSource : IReportSource
{
    ReportRow? Peek();
}

/// <summary>Merges two ordered streams, keeping (ip, probe, time) order.</summary>
internal sealed class MergedReportSource(IPeekableReportSource a, IPeekableReportSource b) : IReportSource
{
    public long Total => a.Total + b.Total;

    public ReportRow? Next()
    {
        var x = a.Peek();
        var y = b.Peek();
        if (x == null)
            return b.Next();
        if (y == null)
            return a.Next();
        return Compare(y, x) < 0 ? b.Next() : a.Next();
    }

    private static int Compare(ReportRow x, ReportRow y)
    {
        var c = string.CompareOrdinal(x.Ip, y.Ip);
        if (c != 0)
            return c;
        c = x.ProbeNo.CompareTo(y.ProbeNo);
        return c != 0 ? c : x.Time.CompareTo(y.Time);
    }

    public void Dispose()
    {
        a.Dispose();
        b.Dispose();
    }
}

/// <summary>Streams one table straight from the cursor, so memory stays constant whatever the size.</summary>
internal sealed class DbReportStream(IDbConnection connection, IDataReader reader, long total, IReadOnlyDictionary<(string, int), string> names)
    : IPeekableReportSource
{
    private ReportRow? _current;
    private bool _done;

    public long Total => total;

    public ReportRow? Peek()
    {
        if (_current != null || _done)
            return _current;
        if (!reader.Read())
        {
            _done = true;
            return null;
        }
        var ip = reader.GetString(0);
        var probe = Convert.ToInt32(reader.GetValue(1), CultureInfo.InvariantCulture);
        var temp = reader.IsDBNull(2) ? null : TempLogRow.ToDouble(reader.GetValue(2));
        var at = reader.IsDBNull(3) ? default : reader.GetDateTime(3);
        return _current = new ReportRow(ip, probe, names.GetValueOrDefault((ip, probe), ""), temp, at);
    }

    public ReportRow? Next()
    {
        var row = Peek();
        _current = null;
        return row;
    }

    public void Dispose()
    {
        reader.Dispose();
        connection.Dispose();
    }
}

/// <summary>
/// Live temp_log rows, merged with archived rows when the range reaches past the
/// retention window (openReportSource in report_jobs.go).
/// </summary>
public sealed class DbReportSourceFactory(
    Db db,
    IMachineRepository machines,
    ArchiveService archive,
    TimeProvider time,
    ILogger<DbReportSourceFactory> logger) : IReportSourceFactory
{
    private const int CommandTimeoutSeconds = 300;

    public async Task<IReportSource> OpenAsync(ReportParams p, CancellationToken ct)
    {
        List<MasterMachine> all = [];
        try
        {
            all = await machines.GetAllAsync(ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError("report - failed to load machines: {Error}", e.Message);
        }
        var names = new Dictionary<(string, int), string>();
        foreach (var m in all)
            names[(m.MachineIP, m.ProbeNo)] = m.MachineName;
        var filter = p.Devices != "" ? DeviceFilter.Parse(p.Devices, all) : null;

        var live = await OpenStreamAsync("temp_log", p, filter, names, ct);
        var cutoff = time.ThaiNow().AddDays(-archive.RetentionDays).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (string.CompareOrdinal(p.StartDate, cutoff) >= 0)
            return live;

        try
        {
            await archive.RestoreRangeAsync(p.StartDate, p.EndDate, ct);
            return new MergedReportSource(live, await OpenStreamAsync("temp_log_archive", p, filter, names, ct));
        }
        catch
        {
            live.Dispose();
            throw;
        }
    }

    private async Task<DbReportStream> OpenStreamAsync(
        string table, ReportParams p, DeviceFilter? filter, IReadOnlyDictionary<(string, int), string> names, CancellationToken ct)
    {
        var args = new DynamicParameters();
        args.Add("start", p.StartDate + " 00:00:00");
        args.Add("end", p.EndDate + " 23:59:59");
        var where = "insert_time BETWEEN @start AND @end";
        if (filter != null)
            where += " AND " + filter.ToSql(args);

        var connection = await db.OpenAsync(ct);
        try
        {
            var total = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
                $"SELECT COUNT(*) FROM {table} WHERE {where}", args, commandTimeout: CommandTimeoutSeconds, cancellationToken: ct));
            var reader = await connection.ExecuteReaderAsync(new CommandDefinition(
                $"SELECT machine_ip, probe_no, temp_value, insert_time FROM {table} WHERE {where} ORDER BY machine_ip, probe_no, insert_time",
                args, commandTimeout: CommandTimeoutSeconds, cancellationToken: ct));
            return new DbReportStream(connection, reader, total, names);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }
}
