using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.ServiceProcess;

namespace TmsBackend.Update;

/// <summary>The service operations the updater needs, so the swap and rollback can be tested.</summary>
public interface IServiceControl
{
    /// <summary>Returns once the service is stopped and no process still runs its exe.</summary>
    void Stop();
    void Start();
}

[SupportedOSPlatform("windows")]
public sealed class WindowsServiceControl(string serviceName, string exePath) : IServiceControl
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(45);

    public void Stop()
    {
        using var service = new ServiceController(serviceName);
        try
        {
            if (service.Status != ServiceControllerStatus.Stopped)
            {
                if (service.Status != ServiceControllerStatus.StopPending)
                    service.Stop();
                service.WaitForStatus(ServiceControllerStatus.Stopped, Wait);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or System.ServiceProcess.TimeoutException)
        {
            // A hung or crashing service: the processes are killed below.
        }
        KillLeftovers();
    }

    public void Start()
    {
        using var service = new ServiceController(serviceName);
        service.Refresh();
        if (service.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending)
            return;
        service.Start();
    }

    // Anything still running the exe would keep the HTTP port and the COM ports.
    private void KillLeftovers()
    {
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exePath)))
        {
            using (process)
            {
                try
                {
                    if (!string.Equals(process.MainModule?.FileName, exePath, StringComparison.OrdinalIgnoreCase))
                        continue;
                    process.Kill();
                    process.WaitForExit(10_000);
                }
                catch (Exception e) when (e is Win32Exception or InvalidOperationException)
                {
                    // Already gone.
                }
            }
        }
    }
}

/// <summary>
/// `tms-updater.exe apply-update &lt;install dir&gt; &lt;service&gt;`: run by the service
/// from a copy of itself. Stops the service, swaps in the downloaded exe, starts
/// it and waits for it to report healthy; otherwise restores the previous exe
/// and skips that version (internal/updater/watchdog.go).
/// </summary>
public static class ApplyUpdateCommand
{
    public const string Name = "apply-update";

    /// <summary>Covers the start-up waits for another instance and for the port.</summary>
    private static readonly TimeSpan HealthTimeout = TimeSpan.FromMinutes(3);

    public static int Run(string[] args)
    {
        if (args.Length != 3 || !OperatingSystem.IsWindows())
            return 2;
        var files = new UpdateFiles(args[1]);
        using var log = new UpdateLog(files.Directory);
        try
        {
            return Apply(files, new WindowsServiceControl(args[2], files.Exe), HealthTimeout, TimeSpan.FromMilliseconds(500), log.Write)
                ? 0
                : 1;
        }
        catch (Exception e)
        {
            log.Write($"update failed: {e}");
            return 1;
        }
    }

    /// <summary>True when the new version is running and healthy.</summary>
    internal static bool Apply(UpdateFiles files, IServiceControl service, TimeSpan healthTimeout, TimeSpan poll, Action<string> log)
    {
        var state = UpdateState.Load(files.State);
        if (!state.Pending || !File.Exists(files.NewExe))
        {
            log("no pending update, nothing to do");
            return false;
        }

        log($"applying {state.From} -> {state.To}");
        service.Stop();
        try
        {
            Swap(files);
        }
        catch
        {
            // Nothing was replaced: bring the current version back up.
            (state with { Pending = false }).Save(files.State);
            service.Start();
            throw;
        }

        try
        {
            service.Start();
            if (WaitHealthy(files.Marker, state.To, healthTimeout, poll))
            {
                (state with { Pending = false }).Save(files.State);
                File.Delete(files.Marker);
                log($"{state.To} is healthy");
                return true;
            }
            log($"{state.To} not healthy after {healthTimeout}, rolling back to {state.From}");
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or IOException)
        {
            log($"{state.To} failed to start ({e.Message}), rolling back to {state.From}");
        }

        service.Stop();
        Rollback(files);
        // Saved before starting, so the restored version sees a finished update.
        (state with { Pending = false, Skip = [.. state.Skip, state.To] }).Save(files.State);
        File.Delete(files.Marker);
        // A service recovery action may have started the bad exe again meanwhile.
        service.Stop();
        service.Start();
        log($"rolled back to {state.From}");
        return false;
    }

    // Windows lets a running exe be renamed but not overwritten.
    private static void Swap(UpdateFiles files)
    {
        File.Delete(files.OldExe);
        File.Move(files.Exe, files.OldExe);
        try
        {
            File.Move(files.NewExe, files.Exe);
        }
        catch
        {
            File.Move(files.OldExe, files.Exe);
            throw;
        }
    }

    private static void Rollback(UpdateFiles files)
    {
        File.Delete(files.BadExe);
        if (File.Exists(files.Exe))
            File.Move(files.Exe, files.BadExe);
        File.Move(files.OldExe, files.Exe);
    }

    private static bool WaitHealthy(string marker, string version, TimeSpan timeout, TimeSpan poll)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                if (File.ReadAllText(marker).Trim() == version)
                    return true;
            }
            catch (IOException)
            {
                // Not written yet, or being written.
            }
            if (clock.Elapsed >= timeout)
                return false;
            Thread.Sleep(poll);
        }
    }

    /// <summary>logs/update.log, trimmed to its newest half when it grows large.</summary>
    private sealed class UpdateLog : IDisposable
    {
        private const int MaxBytes = 200 * 1024;
        private readonly StreamWriter _writer;

        public UpdateLog(string directory)
        {
            var logs = Directory.CreateDirectory(Path.Combine(directory, "logs")).FullName;
            var path = Path.Combine(logs, "update.log");
            if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                File.WriteAllBytes(path, File.ReadAllBytes(path)[^(MaxBytes / 2)..]);
            _writer = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        }

        public void Write(string message) =>
            _writer.WriteLine($"{DateTime.Now.ToString("yyyy/MM/dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)} {message}");

        public void Dispose() => _writer.Dispose();
    }
}
