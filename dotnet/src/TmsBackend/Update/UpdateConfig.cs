using TmsBackend.Config;

namespace TmsBackend.Update;

public static class UpdateConfig
{
    public static UpdateSettings From(AppOptions o, string version, string installDirectory, string serviceName, bool isService)
    {
        var windowOk = UpdateWindow.TryParse(o.UpdateWindow, out var window);
        var exe = Path.GetFileName(Environment.ProcessPath);
        var reason =
            !o.UpdateEnabled ? "UPDATE_ENABLED=false"
            : !isService ? "only the installed Windows service updates itself"
            : !string.Equals(exe, UpdateFiles.ExeName, StringComparison.OrdinalIgnoreCase) ? $"exe is not named {UpdateFiles.ExeName}"
            // A typo must not turn "at night only" into "any time".
            : !windowOk ? $"UPDATE_WINDOW={o.UpdateWindow} is invalid (want HH:MM-HH:MM or always)"
            : null;

        return new UpdateSettings
        {
            InstallDirectory = installDirectory,
            CurrentVersion = version,
            ServiceName = serviceName,
            DisabledReason = reason,
            ListUrl = o.UpdateApiUrl != "" ? o.UpdateApiUrl : $"https://api.github.com/repos/{o.UpdateRepo}/releases?per_page=30",
            IncludePrerelease = o.UpdatePrerelease,
            CheckInterval = o.UpdateCheckInterval < TimeSpan.FromMinutes(1) ? TimeSpan.FromMinutes(1) : o.UpdateCheckInterval,
            Window = window,
        };
    }

    public static HttpClient CreateHttpClient(string version)
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        // GitHub rejects requests without a User-Agent.
        http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "tms-backend-updater/" + version);
        http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        return http;
    }
}
