using System.Text.Json;
using System.Text.Json.Serialization;

namespace TmsBackend.Update;

/// <summary>
/// The paths the updater uses in the install directory:
/// tms-backend.exe (what the service runs), .new (downloaded and verified),
/// .old (previous, kept until the update is confirmed), .bad (rolled back),
/// update_state.json, update_ok (written by the new version once it serves)
/// and update\tms-updater.exe (a copy of the running exe that applies the update).
/// </summary>
public sealed record UpdateFiles(string Directory)
{
    public const string ExeName = "tms-backend.exe";

    public string Exe => Path.Combine(Directory, ExeName);
    public string NewExe => Exe + ".new";
    public string OldExe => Exe + ".old";
    public string BadExe => Exe + ".bad";
    public string State => Path.Combine(Directory, "update_state.json");
    public string Marker => Path.Combine(Directory, "update_ok");
    public string Helper => Path.Combine(Directory, "update", "tms-updater.exe");
}

/// <summary>Persisted across the restart, in the same shape as the Go build's.</summary>
public sealed record UpdateState
{
    /// <summary>True from the start of an update until the new version is confirmed or rolled back.</summary>
    [JsonPropertyName("pending")]
    public bool Pending { get; init; }

    [JsonPropertyName("from")]
    public string From { get; init; } = "";

    [JsonPropertyName("to")]
    public string To { get; init; } = "";

    [JsonPropertyName("startedAt")]
    public DateTimeOffset StartedAt { get; init; }

    /// <summary>Versions that were rolled back and are never retried; a higher release fixes them.</summary>
    [JsonPropertyName("skip")]
    public IReadOnlyList<string> Skip { get; init; } = [];

    public static UpdateState Load(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<UpdateState>(File.ReadAllBytes(path)) ?? new UpdateState();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return new UpdateState();
        }
    }

    public void Save(string path)
    {
        var tmp = path + ".tmp";
        File.WriteAllBytes(tmp, JsonSerializer.SerializeToUtf8Bytes(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, path, overwrite: true);
    }
}
