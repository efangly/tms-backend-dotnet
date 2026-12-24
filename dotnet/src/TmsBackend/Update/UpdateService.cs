using System.Diagnostics;
using System.Text.Json.Serialization;

namespace TmsBackend.Update;

public sealed record UpdateSettings
{
    public required string InstallDirectory { get; init; }
    public required string CurrentVersion { get; init; }
    public required string ServiceName { get; init; }
    /// <summary>Why updating is off, or null when it is on.</summary>
    public string? DisabledReason { get; init; }
    public string ListUrl { get; init; } = "";
    public bool IncludePrerelease { get; init; }
    public TimeSpan CheckInterval { get; init; } = TimeSpan.FromHours(6);
    public UpdateWindow Window { get; init; } = UpdateWindow.Always;
}

public static class UpdateStates
{
    public const string Disabled = "disabled";
    public const string Idle = "idle";
    public const string Checking = "checking";
    public const string UpToDate = "up-to-date";
    public const string Downloading = "downloading";
    public const string Waiting = "waiting";
    public const string Applying = "applying";
    public const string Error = "error";
}

/// <summary>Served on GET /api/update/status.</summary>
public sealed record UpdateStatus
{
    [JsonPropertyName("current")]
    public required string Current { get; init; }

    [JsonPropertyName("latest"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Latest { get; init; }

    [JsonPropertyName("state")]
    public string State { get; init; } = UpdateStates.Idle;

    [JsonPropertyName("reason"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }

    [JsonPropertyName("lastCheck"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? LastCheck { get; init; }

    [JsonPropertyName("lastError"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastError { get; init; }
}

/// <summary>Work that a restart would cut off, such as a running Report Job.</summary>
public interface IBusyCheck
{
    bool Busy { get; }
}

public interface IUpdateLauncher
{
    /// <summary>Starts the separate process that stops the service, swaps the exe and starts it again.</summary>
    void Launch(UpdateFiles files, string serviceName);
}

public sealed class UpdateLauncher : IUpdateLauncher
{
    public void Launch(UpdateFiles files, string serviceName)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(files.Helper)!);
        // A copy, so the exe being replaced is not the one doing the replacing.
        File.Copy(files.Exe, files.Helper, overwrite: true);
        var start = new ProcessStartInfo(files.Helper) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { ApplyUpdateCommand.Name, files.Directory, serviceName })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("could not start the updater");
    }
}

/// <summary>
/// Checks GitHub Releases on an interval, downloads and verifies a newer
/// version, waits for the update window and for running work, then hands over to
/// the updater process (internal/updater/updater.go).
/// </summary>
public sealed class UpdateService : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan WaitPoll = TimeSpan.FromMinutes(1);
    /// <summary>Still running this long after launching the updater means it failed.</summary>
    private static readonly TimeSpan ApplyTimeout = TimeSpan.FromMinutes(10);

    private readonly UpdateSettings _settings;
    private readonly UpdateFiles _files;
    private readonly ReleaseClient _releases;
    private readonly IUpdateLauncher _launcher;
    private readonly IEnumerable<IBusyCheck> _busy;
    private readonly TimeProvider _time;
    private readonly ILogger<UpdateService> _logger;
    private readonly SemaphoreSlim _checkNow = new(0, 1);
    private readonly Lock _lock = new();
    private UpdateStatus _status;
    private volatile bool _applyNow;

    public UpdateService(UpdateSettings settings, ReleaseClient releases, IUpdateLauncher launcher,
        IEnumerable<IBusyCheck> busy, TimeProvider time, ILogger<UpdateService> logger)
    {
        (_settings, _releases, _launcher, _busy, _time, _logger) = (settings, releases, launcher, busy, time, logger);
        _files = new UpdateFiles(settings.InstallDirectory);

        var reason = settings.DisabledReason
            ?? (SemVer.TryParse(settings.CurrentVersion, out _) ? null : $"not a release build ({settings.CurrentVersion})");
        _status = new UpdateStatus
        {
            Current = settings.CurrentVersion,
            State = reason == null ? UpdateStates.Idle : UpdateStates.Disabled,
            Reason = reason,
        };
    }

    public UpdateStatus Status
    {
        get
        {
            lock (_lock)
                return _status;
        }
    }

    public bool Enabled => Status.State != UpdateStates.Disabled;

    /// <summary>Checks without waiting for the interval; <paramref name="applyNow"/> also skips the update window.</summary>
    public void CheckNow(bool applyNow = false)
    {
        if (applyNow)
            _applyNow = true;
        lock (_lock)
        {
            if (_checkNow.CurrentCount == 0)
                _checkNow.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled)
        {
            _logger.LogInformation("Updater disabled: {Reason}", Status.Reason);
            return;
        }
        Housekeep();
        try
        {
            var delay = InitialDelay;
            while (true)
            {
                await WaitAsync(delay, stoppingToken);
                var applying = await RunCycleAsync(stoppingToken);
                // The updater now stops this service; being alive afterwards means it failed.
                if (applying)
                {
                    await Task.Delay(ApplyTimeout, _time, stoppingToken);
                    Fail("the updater did not restart the service, see logs/update.log");
                }
                delay = _settings.CheckInterval;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Returns when the delay is over or a check is requested.</summary>
    private async Task WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var requested = _checkNow.WaitAsync(cts.Token);
        await Task.WhenAny(requested, Task.Delay(delay, _time, cts.Token));
        await cts.CancelAsync();
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>One check, download, wait and apply pass. True once the updater was launched.</summary>
    internal async Task<bool> RunCycleAsync(CancellationToken ct)
    {
        try
        {
            Set(s => s with { State = UpdateStates.Checking });
            var release = await _releases.FindLatestAsync(_settings.ListUrl, _settings.IncludePrerelease, ct);
            Set(s => s with { LastCheck = _time.GetLocalNow().DateTime });
            SemVer.TryParse(_settings.CurrentVersion, out var current);

            if (release != null)
                Set(s => s with { Latest = release.Version.ToString() });
            if (release == null || release.Version.CompareTo(current) <= 0)
                return UpToDate(null);
            var version = release.Version.ToString();
            if (UpdateState.Load(_files.State).Skip.Contains(version))
                return UpToDate($"version {version} was rolled back; waiting for a newer release");

            _logger.LogInformation("Updater: downloading {Latest} (current {Current})", version, _settings.CurrentVersion);
            Set(s => s with { State = UpdateStates.Downloading, Reason = null });
            await _releases.DownloadAsync(release, _files.NewExe, ct);

            while (WaitReason() is { } reason)
            {
                Set(s => s with { State = UpdateStates.Waiting, Reason = reason });
                await WaitAsync(WaitPoll, ct);
            }

            Set(s => s with { State = UpdateStates.Applying, Reason = "restarting into " + version });
            Apply(version);
            return true;
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Fail(e.Message);
            return false;
        }
        finally
        {
            _applyNow = false;
        }
    }

    private bool UpToDate(string? reason)
    {
        Set(s => s with { State = UpdateStates.UpToDate, Reason = reason, LastError = null });
        return false;
    }

    private string? WaitReason()
    {
        if (!_applyNow && !_settings.Window.Contains(_time.GetLocalNow().DateTime))
            return $"waiting for update window {_settings.Window}";
        return _busy.Any(b => b.Busy) ? "waiting for running jobs to finish" : null;
    }

    private void Apply(string version)
    {
        var state = UpdateState.Load(_files.State) with
        {
            Pending = true, From = _settings.CurrentVersion, To = version, StartedAt = _time.GetUtcNow(),
        };
        File.Delete(_files.Marker);
        state.Save(_files.State);
        try
        {
            _launcher.Launch(_files, _settings.ServiceName);
        }
        catch
        {
            (state with { Pending = false }).Save(_files.State);
            throw;
        }
        _logger.LogInformation("Updater: installing {Version}, the service will restart", version);
    }

    /// <summary>
/// Removes leftovers of finished updates. A recent pending update is left alone.
/// The rolled-back exe (.bad) stays for diagnosis until the next rollback or a reinstall.
/// </summary>
    internal void Housekeep()
    {
        var state = UpdateState.Load(_files.State);
        if (state.Pending && _time.GetUtcNow() - state.StartedAt < ApplyTimeout)
            return;
        try
        {
            if (state.Pending)
                (state with { Pending = false }).Save(_files.State);
            foreach (var path in new[] { _files.NewExe, _files.NewExe + ".part", _files.OldExe, _files.Marker, _files.Helper })
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Updater: cleanup failed: {Error}", e.Message);
        }
    }

    private void Fail(string error)
    {
        _logger.LogError("Updater: {Error}", error);
        Set(s => s with { State = UpdateStates.Error, LastError = error });
    }

    private void Set(Func<UpdateStatus, UpdateStatus> change)
    {
        lock (_lock)
            _status = change(_status);
    }

    /// <summary>
    /// Called once the app is serving, or failed only because of its
    /// environment (the port is taken), which is no reason to roll back. If this
    /// run is a pending update, tells the updater it may finish.
    /// </summary>
    public static void MarkHealthy(string installDirectory, string currentVersion, ILogger logger)
    {
        var files = new UpdateFiles(installDirectory);
        var state = UpdateState.Load(files.State);
        if (!state.Pending || state.To != currentVersion)
            return;
        try
        {
            File.WriteAllText(files.Marker, currentVersion);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogError("Updater: write healthy marker: {Error}", e.Message);
        }
    }
}
