using System.Net;
using System.Net.Sockets;
using TmsBackend.Infrastructure;

namespace TmsBackend.Tests.Infrastructure;

public sealed class StartupGuardTests
{
    [Fact]
    public async Task SecondHolderIsRefusedUntilTheFirstLetsGo()
    {
        var name = @"Local\tms-test-" + Guid.NewGuid();
        var first = await StartupGuard.AcquireAsync(name, TimeSpan.Zero, CancellationToken.None);
        Assert.NotNull(first);
        Assert.Null(await StartupGuard.AcquireAsync(name, TimeSpan.Zero, CancellationToken.None));

        var waiting = StartupGuard.AcquireAsync(name, TimeSpan.FromSeconds(10), CancellationToken.None);
        first.Dispose();
        using var second = await waiting;
        Assert.NotNull(second);
    }

    [Fact]
    public async Task WaitsForABusyPort()
    {
        var holder = new TcpListener(IPAddress.IPv6Any, 0);
        holder.Server.DualMode = true;
        holder.Start();
        var port = ((IPEndPoint)holder.LocalEndpoint).Port;

        Assert.False(await StartupGuard.WaitForPortAsync(port, TimeSpan.Zero, CancellationToken.None));

        var waiting = StartupGuard.WaitForPortAsync(port, TimeSpan.FromSeconds(10), CancellationToken.None);
        holder.Stop();
        Assert.True(await waiting);
    }
}
