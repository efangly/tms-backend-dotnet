using System.Text.Json.Serialization;

namespace TmsBackend.Reports;

/// <summary>One temperature reading in a Report.</summary>
public sealed record ReportRow(string Ip, int ProbeNo, string MachineName, double? Temp, DateTime Time);

/// <summary>Selects the data in a Report. Dates are YYYY-MM-DD.</summary>
public sealed record ReportParams(string StartDate, string EndDate, string Devices);

/// <summary>Streams the rows of a Report in (ip, probe, time) order.</summary>
public interface IReportSource : IDisposable
{
    /// <summary>The number of rows <see cref="Next"/> will yield, for the row limit and progress.</summary>
    long Total { get; }

    /// <summary>The next row, or null when there are no more.</summary>
    ReportRow? Next();
}

public interface IReportSourceFactory
{
    Task<IReportSource> OpenAsync(ReportParams parameters, CancellationToken ct);
}

public static class ReportStatus
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Done = "done";
    public const string Failed = "failed";
}

/// <summary>Snapshot of a Report Job, as served by the API.</summary>
public sealed record ReportJob
{
    [JsonPropertyName("jobId")]
    public required string Id { get; init; }

    [JsonPropertyName("status")]
    public string Status { get; init; } = ReportStatus.Queued;

    [JsonPropertyName("progress")]
    public int Progress { get; init; }

    [JsonPropertyName("error"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Error { get; init; }

    [JsonPropertyName("rows"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Rows { get; init; }

    [JsonPropertyName("pages"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Pages { get; init; }

    [JsonPropertyName("createdAt")]
    public DateTime CreatedAt { get; init; }

    [JsonPropertyName("finishedAt"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? FinishedAt { get; init; }

    [JsonIgnore]
    public ReportParams Params { get; init; } = new("", "", "");

    [JsonIgnore]
    public string? FilePath { get; init; }
}
