using System.Globalization;
using System.Text.Json;
using TmsBackend.Json;
using TmsBackend.Reports;

namespace TmsBackend.Endpoints;

/// <summary>Report Jobs: generate the temperature Report as a PDF in the background.</summary>
public static class ReportEndpoints
{
    private static readonly JsonSerializerOptions RequestJson = new(GoJson.Options) { PropertyNameCaseInsensitive = true };

    public static void MapReportJobs(this IEndpointRouteBuilder api)
    {
        api.MapPost("/reports/templog/jobs", Create);
        api.MapGet("/reports/jobs/{id}", Get);
        api.MapGet("/reports/jobs/{id}/file", Download);
    }

    private sealed class Body
    {
        public string? StartDate { get; set; }
        public string? EndDate { get; set; }
        public string? Devices { get; set; }
    }

    private static async Task<IResult> Create(HttpRequest req, ReportJobManager jobs, CancellationToken ct)
    {
        // As in Go, an unreadable body is ignored and the query string fills the gaps.
        Body? body = null;
        if (req.ContentType?.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) == true)
        {
            try
            {
                body = await JsonSerializer.DeserializeAsync<Body>(req.Body, RequestJson, ct);
            }
            catch (JsonException)
            {
            }
        }
        string Value(string? fromBody, string key) => string.IsNullOrEmpty(fromBody) ? req.Query[key].ToString() : fromBody;
        var p = new ReportParams(Value(body?.StartDate, "startDate"), Value(body?.EndDate, "endDate"), Value(body?.Devices, "devices"));

        if (p.StartDate == "" || p.EndDate == "")
            return Error(400, "startDate and endDate are required");
        if (!IsDate(p.StartDate))
            return Error(400, "invalid startDate format, use YYYY-MM-DD");
        if (!IsDate(p.EndDate))
            return Error(400, "invalid endDate format, use YYYY-MM-DD");

        return jobs.Submit(p) is { } job
            ? Results.Json(job, statusCode: 202)
            : Error(429, "too many reports are being generated, try again later");
    }

    private static IResult Get(string id, ReportJobManager jobs) =>
        jobs.Get(id) is { } job ? Results.Json(job) : Error(404, "report job not found");

    private static IResult Download(string id, ReportJobManager jobs, HttpResponse response)
    {
        if (jobs.Get(id) is not { } job)
            return Error(404, "report job not found");
        if (job.Status != ReportStatus.Done || job.FilePath == null)
            return Results.Json(new { error = "report is not ready", status = job.Status }, statusCode: 409);

        FileStream file;
        try
        {
            // FileShare.Delete: an open download must not block expiry.
            file = new FileStream(job.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        }
        catch (IOException)
        {
            return Error(410, "report file is no longer available");
        }
        response.Headers.ContentDisposition = $"attachment; filename=\"templog-report-{job.Id[..8]}.pdf\"";
        return Results.Stream(file, "application/pdf");
    }

    private static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);

    private static bool IsDate(string s) =>
        DateTime.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
}
