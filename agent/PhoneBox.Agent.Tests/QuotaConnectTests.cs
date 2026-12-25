using System.Net;
using System.Net.Sockets;
using PhoneBox.Agent;
using Xunit;

public sealed class QuotaConnectTests
{
    [Fact]
    public void Ipv4AddressesAreTriedBeforeIpv6ButKeepTheirOrder()
    {
        // api.anthropic.com resolves to an IPv6 address first; on networks where IPv6 is advertised but not
        // routable, .NET failed with "Socket is not connected" instead of using the IPv4 address after it.
        var addresses = new[]
        {
            IPAddress.Parse("2607:6bc0::10"), IPAddress.Parse("160.79.104.10"),
            IPAddress.Parse("fe80::1"), IPAddress.Parse("10.0.0.2"),
        };

        var ordered = QuotaMonitor.Ipv4First(addresses).Select(a => a.ToString()).ToArray();

        Assert.Equal(["160.79.104.10", "10.0.0.2", "2607:6bc0::10", "fe80::1"], ordered);
    }

    [Fact]
    public async Task ConnectsToAnIpv4Listener()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accept = listener.AcceptTcpClientAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var stream = await QuotaMonitor.ConnectIpv4First(new DnsEndPoint("127.0.0.1", port), cts.Token);
        using var server = await accept;

        await stream.WriteAsync(new byte[] { 42 }, cts.Token);
        var buffer = new byte[1];
        Assert.Equal(1, await server.GetStream().ReadAsync(buffer, cts.Token));
        Assert.Equal(42, buffer[0]);
    }

    [Fact]
    public async Task FailsWithAnHttpErrorWhenNothingListens()
    {
        var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var port = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAsync<HttpRequestException>(async () =>
            await QuotaMonitor.ConnectIpv4First(new DnsEndPoint("127.0.0.1", port), cts.Token));
    }

    [Fact]
    public async Task DeadAddressesLeaveTimeForTheLastOne()
    {
        // three addresses that never answer, then one that does: before, each took a fixed share of the request
        // timeout, so the working one was never reached. Every address is IPv4 so the order stays as given.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var addresses = new[]
        {
            IPAddress.Parse("10.255.255.1"), IPAddress.Parse("10.255.255.2"), IPAddress.Parse("10.255.255.3"), IPAddress.Loopback,
        };
        var tried = new List<IPAddress>();

        var budget = TimeSpan.FromSeconds(4);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await using var stream = await QuotaMonitor.ConnectInOrder(addresses, port, budget, async (socket, endpoint, token) =>
        {
            tried.Add(endpoint.Address);
            if (IPAddress.IsLoopback(endpoint.Address)) await socket.ConnectAsync(endpoint, token);
            else await Task.Delay(Timeout.Infinite, token); // pending until this attempt's share of the budget ends
        }, CancellationToken.None);

        Assert.Equal(addresses, tried);
        // the dead ones share the budget: three times all of it would be 12 s. The room above it is for a busy CI runner.
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, budget * 2);
    }

    [Fact]
    public async Task ABudgetThatRanOutStillTriesEveryAddress()
    {
        // the computer slept, or was too busy to wake the timers, while the first address was tried
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await using var stream = await QuotaMonitor.ConnectInOrder([IPAddress.Parse("10.255.255.1"), IPAddress.Loopback], port, TimeSpan.FromMilliseconds(20), async (socket, endpoint, token) =>
        {
            // without the attempt's own short limit: a busy CI runner can need longer than that even for this connection
            if (IPAddress.IsLoopback(endpoint.Address)) { token.ThrowIfCancellationRequested(); await socket.ConnectAsync(endpoint, CancellationToken.None); return; }
            await Task.Delay(100, CancellationToken.None); // past the whole budget
            throw new SocketException((int)SocketError.TimedOut);
        }, CancellationToken.None);
        Assert.NotNull(stream);
    }

    [Fact]
    public async Task TheSocketIsDisposedWhenTheCallerCancels()
    {
        Socket? attempted = null;
        var started = new TaskCompletionSource();
        using var cts = new CancellationTokenSource();

        var connecting = QuotaMonitor.ConnectInOrder([IPAddress.Loopback], 9, TimeSpan.FromSeconds(30), async (socket, _, token) =>
        {
            attempted = socket;
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        }, cts.Token).AsTask();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15)); // a connect that never starts fails, not stands still
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting);
        Assert.Throws<ObjectDisposedException>(() => attempted!.Available);
    }
}
