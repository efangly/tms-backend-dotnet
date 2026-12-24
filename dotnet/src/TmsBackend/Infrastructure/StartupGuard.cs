using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using TmsBackend.Config;

namespace TmsBackend.Infrastructure;

public sealed class AnotherInstanceException() : Exception("another TMS Backend instance is already running");

/// <summary>
/// Runs before the web server binds (register it first): refuses to start beside
/// another instance, which would poll the same devices and hold the same COM
/// ports, and gives a previous process time to release the HTTP port
/// (internal/singleton and utils.ListenWithRetry). It is a hosted service so the
/// Windows SCM already sees the service as running while this waits.
/// </summary>
public sealed class StartupGuard(AppOptions options, ILogger<StartupGuard> logger) : IHostedService, IDisposable
{
    /// <summary>The same name as the Go build, so the two cannot run side by side either.</summary>
    public const string MutexName = @"Global\TMSBackendServer";

    private static readonly TimeSpan InstanceWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PortWait = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RetryEvery = TimeSpan.FromMilliseconds(500);

    private Mutex? _mutex;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _mutex = await AcquireAsync(MutexName, InstanceWait, cancellationToken)
            ?? throw new AnotherInstanceException();

        if (!await WaitForPortAsync(options.Port, PortWait, cancellationToken))
        {
            // Let the server try anyway, so its own error is reported too.
            logger.LogError("Port {Port} is still in use after {Seconds}s", options.Port, PortWait.TotalSeconds);
            var holders = DescribePortHolder(options.Port);
            if (holders != "")
                logger.LogError("netstat entries for port {Port}:\n{Entries}", options.Port, holders);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose() => _mutex?.Dispose();

    /// <summary>
    /// Holds a named mutex for as long as it is not disposed. Ownership is by
    /// existence of the object, so no thread has to release it. Null when
    /// another holder is still there after <paramref name="wait"/>.
    /// </summary>
    internal static async Task<Mutex?> AcquireAsync(string name, TimeSpan wait, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                var mutex = new Mutex(false, name, out var createdNew);
                if (createdNew)
                    return mutex;
                mutex.Dispose();
            }
            catch (UnauthorizedAccessException)
            {
                // Held by another account (the service runs as LocalSystem).
            }
            if (clock.Elapsed >= wait)
                return null;
            await Task.Delay(RetryEvery, ct);
        }
    }

    internal static async Task<bool> WaitForPortAsync(int port, TimeSpan wait, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var socket = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp) { DualMode = true };
                socket.ExclusiveAddressUse = true;
                socket.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
                socket.Listen();
                return true;
            }
            catch (SocketException)
            {
                if (clock.Elapsed >= wait)
                    return false;
                await Task.Delay(RetryEvery, ct);
            }
        }
    }

    private static string DescribePortHolder(int port)
    {
        try
        {
            using var netstat = Process.Start(new ProcessStartInfo("netstat", "-ano -p TCP")
            {
                RedirectStandardOutput = true,
                CreateNoWindow = true,
                UseShellExecute = false,
            });
            if (netstat == null)
                return "";
            var output = netstat.StandardOutput.ReadToEnd();
            netstat.WaitForExit(5000);
            return string.Join('\n', output.Split('\n').Where(l => l.Contains($":{port} ")).Select(l => l.Trim()));
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or IOException)
        {
            return "";
        }
    }
}
