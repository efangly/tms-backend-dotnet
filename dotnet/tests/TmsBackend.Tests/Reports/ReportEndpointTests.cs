using System.Net;
using System.Text;
using System.Text.Json;
using TmsBackend.Reports;
using TmsBackend.Tests.Endpoints;

namespace TmsBackend.Tests.Reports;

/// <summary>Port of internal/handlers/report_jobs_test.go.</summary>
public sealed class ReportEndpointTests : IAsyncLifetime
{
    private const string Jobs = "/api/reports/templog/jobs";
    private const string Valid = """{"startDate":"2026-11-05","endDate":"2026-11-06","devices":"10.0.0.1"}""";

    private readonly ApiFixture _f = new();

    public Task InitializeAsync() => _f.StartAsync();

    public async Task DisposeAsync() => await _f.DisposeAsync();

    private Task<HttpResponseMessage> PostAsync(string body, string url = Jobs) =>
        _f.Client.PostAsync(url, new StringContent(body, Encoding.UTF8, "application/json"));

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"startDate":"2026-11-05"}""")]
    [InlineData("""{"startDate":"05/11/2026","endDate":"2026-11-06"}""")]
    [InlineData("""{"startDate":"2026-11-05","endDate":"nope"}""")]
    public async Task RejectsBadParameters(string body) =>
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(body)).StatusCode);

    [Fact]
    public async Task QueryStringFillsMissingBodyFields()
    {
        var response = await PostAsync("not json", Jobs + "?startDate=2026-11-05&endDate=2026-11-06");
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
    }

    [Fact]
    public async Task CreatePollAndDownload()
    {
        var created = await PostAsync(Valid);
        Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
        var json = await JsonAsync(created);
        var id = json.GetProperty("jobId").GetString()!;
        Assert.Equal("queued", json.GetProperty("status").GetString());
        Assert.False(json.TryGetProperty("error", out _));
        Assert.False(json.TryGetProperty("finishedAt", out _));

        await ReportRows.WaitForAsync(_f.Reports, id, ReportStatus.Done);
        var status = await JsonAsync(await _f.Client.GetAsync($"/api/reports/jobs/{id}"));
        Assert.Equal(100, status.GetProperty("progress").GetInt32());
        Assert.Equal(3, status.GetProperty("rows").GetInt32());

        var file = await _f.Client.GetAsync($"/api/reports/jobs/{id}/file");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal("application/pdf", file.Content.Headers.ContentType!.MediaType);
        Assert.Equal($"templog-report-{id[..8]}.pdf", file.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
        Assert.StartsWith("%PDF-", Encoding.Latin1.GetString(await file.Content.ReadAsByteArrayAsync())[..5]);
    }

    [Theory]
    [InlineData("/api/reports/jobs/nope")]
    [InlineData("/api/reports/jobs/nope/file")]
    public async Task UnknownJobIs404(string url) =>
        Assert.Equal(HttpStatusCode.NotFound, (await _f.Client.GetAsync(url)).StatusCode);

    [Fact]
    public async Task NotReadyIs409_AndFullQueueIs429()
    {
        using var gate = new ManualResetEventSlim();
        _f.ReportSources.Open = _ => new ListReportSource(ReportRows.Make(1)) { Gate = gate };
        try
        {
            var first = (await JsonAsync(await PostAsync(Valid))).GetProperty("jobId").GetString()!;
            await ReportRows.WaitForAsync(_f.Reports, first, ReportStatus.Running);

            var file = await _f.Client.GetAsync($"/api/reports/jobs/{first}/file");
            Assert.Equal(HttpStatusCode.Conflict, file.StatusCode);
            Assert.Equal("""{"error":"report is not ready","status":"running"}""", await file.Content.ReadAsStringAsync());

            for (var i = 0; i < 10; i++)
                Assert.Equal(HttpStatusCode.Accepted, (await PostAsync(Valid)).StatusCode);
            Assert.Equal(HttpStatusCode.TooManyRequests, (await PostAsync(Valid)).StatusCode);
        }
        finally
        {
            gate.Set();
        }
    }
}
