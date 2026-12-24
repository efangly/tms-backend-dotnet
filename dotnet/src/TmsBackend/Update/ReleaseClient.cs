using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TmsBackend.Update;

public sealed record Release(SemVer Version, string ExeUrl, string ChecksumsUrl);

/// <summary>
/// Reads GitHub Releases. The asset names differ from the Go build's, and the
/// releases are published with --latest=false, so Go machines never install
/// these; for the same reason the whole list is read rather than "latest".
/// </summary>
public sealed class ReleaseClient(HttpClient http)
{
    public const string ExeAsset = "tms-backend-service.exe";
    public const string ChecksumsAsset = "checksums-v3.txt";
    private const int MinMajor = 3;
    private const long MaxExeBytes = 200L * 1024 * 1024;

    private sealed record Asset(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("browser_download_url")] string Url);

    private sealed record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string? Tag,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("prerelease")] bool Prerelease,
        [property: JsonPropertyName("assets")] List<Asset>? Assets);

    /// <summary>The highest installable version in the list, or null when there is none.</summary>
    public async Task<Release?> FindLatestAsync(string listUrl, bool includePrerelease, CancellationToken ct)
    {
        using var response = await GetAsync(listUrl, ct);
        await using var body = await response.Content.ReadAsStreamAsync(ct);
        var releases = await JsonSerializer.DeserializeAsync<List<GitHubRelease>>(body, cancellationToken: ct) ?? [];

        Release? best = null;
        foreach (var r in releases)
        {
            if (r.Draft || (r.Prerelease && !includePrerelease) || !SemVer.TryParse(r.Tag, out var version) || version.Major < MinMajor)
                continue;
            var exe = r.Assets?.FirstOrDefault(a => a.Name == ExeAsset)?.Url;
            var sums = r.Assets?.FirstOrDefault(a => a.Name == ChecksumsAsset)?.Url;
            if (exe == null || sums == null)
                continue;
            if (best == null || version.CompareTo(best.Version) > 0)
                best = new Release(version, exe, sums);
        }
        return best;
    }

    /// <summary>Downloads the exe to <paramref name="destination"/>, which is only created once the sha256 matches.</summary>
    public async Task DownloadAsync(Release release, string destination, CancellationToken ct)
    {
        string checksums;
        using (var response = await GetAsync(release.ChecksumsUrl, ct))
            checksums = await response.Content.ReadAsStringAsync(ct);
        var want = ParseChecksum(checksums, ExeAsset);

        var tmp = destination + ".part";
        try
        {
            using var download = await GetAsync(release.ExeUrl, ct);
            await using (var source = await download.Content.ReadAsStreamAsync(ct))
            await using (var file = File.Create(tmp))
            {
                var buffer = new byte[81920];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    if ((total += read) > MaxExeBytes)
                        throw new InvalidDataException($"download exceeds {MaxExeBytes} bytes");
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }

            string got;
            await using (var file = File.OpenRead(tmp))
                got = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
            if (got != want)
                throw new InvalidDataException($"checksum mismatch: got {got}, want {want}");
            File.Move(tmp, destination, overwrite: true);
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    /// <summary>The sha256 of <paramref name="name"/> in a sha256sum listing.</summary>
    internal static string ParseChecksum(string listing, string name)
    {
        foreach (var line in listing.Split('\n'))
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length == 2 && fields[1].TrimStart('*') == name)
            {
                return fields[0].Length == 64
                    ? fields[0].ToLowerInvariant()
                    : throw new InvalidDataException($"bad checksum for {name}");
            }
        }
        throw new InvalidDataException($"no checksum for {name}");
    }

    private async Task<HttpResponseMessage> GetAsync(string url, CancellationToken ct)
    {
        var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode)
            return response;
        response.Dispose();
        throw new HttpRequestException($"GET {url}: {(int)response.StatusCode} {response.ReasonPhrase}");
    }
}
