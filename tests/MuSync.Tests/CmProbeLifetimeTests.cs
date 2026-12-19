using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MuSync.Utils;
using SteamKit2;
using SteamKit2.Discovery;
using Xunit;

namespace MuSync.Tests;

public class CmProbeLifetimeTests
{
    private static ServerRecord[] Servers(int count = 10) => Enumerable.Range(1, count)
        .Select(i => ServerRecord.CreateServer("127.0.0.1", 20000 + i, ProtocolTypes.Tcp)).ToArray();

    [Fact]
    public async Task CacheIsReusedUntilInvalidated()
    {
        var calls = 0;
        var probe = new CmReachabilityProbe((_, _) => { Interlocked.Increment(ref calls); return Task.FromResult(true); });
        await probe.OrderAsync(Servers());
        await probe.OrderAsync(Servers());
        Assert.Equal(10, calls);
        probe.InvalidateCache();
        await probe.OrderAsync(Servers());
        Assert.Equal(20, calls);
    }

    [Fact]
    public async Task OldNetworkResultsCannotPopulateTheNewCache()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var probe = new CmReachabilityProbe(async (_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 2) started.TrySetResult();
            await release.Task.WaitAsync(token);
            return true;
        });
        var old = probe.OrderAsync(Servers(2));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        probe.InvalidateCache();
        release.TrySetResult();
        await old;
        await probe.OrderAsync(Servers(2));
        Assert.Equal(4, calls);
    }

    [Fact]
    public async Task CancellationDrainsAllProbeWorkers()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var probe = new CmReachabilityProbe(async (_, token) =>
        {
            Interlocked.Increment(ref active);
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, token); return true; }
            finally { Interlocked.Decrement(ref active); }
        });
        using var cancellation = new CancellationTokenSource();
        var ordering = probe.OrderAsync(Servers(), cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ordering);
        Assert.Equal(0, Volatile.Read(ref active));
    }

    [Fact]
    public async Task SimultaneousProbesAndInvalidationsDoNotCorruptCache()
    {
        var probe = new CmReachabilityProbe(async (server, _) =>
        {
            await Task.Yield();
            return server.GetPort() % 2 == 0;
        });
        var tasks = Enumerable.Range(0, 50).Select(async _ =>
        {
            probe.InvalidateCache();
            var ordered = await probe.OrderAsync(Servers());
            Assert.Equal(10, ordered.Count);
            Assert.All(ordered.Take(5), server => Assert.Equal(0, server.GetPort() % 2));
        });
        await Task.WhenAll(tasks);
    }
}
