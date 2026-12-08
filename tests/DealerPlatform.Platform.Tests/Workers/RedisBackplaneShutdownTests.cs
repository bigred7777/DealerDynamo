using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using DealerPlatform.Api.Realtime;
using DealerPlatform.Testing;
using DealerPlatform.Testing.Api;
using DealerPlatform.Workers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DealerPlatform.Platform.Tests.Workers;

/// <summary>
/// Plan 4 Task 15 (carried requirement 2): the SignalR Redis backplane's dispose sends UNSUBSCRIBE synchronously, and a Redis that does not
/// answer in time (a cold container, a network blip at shutdown) made disposing the Workers host throw a <c>RedisTimeoutException</c> (the flaky
/// <c>SchedulerTests.Workers_host_runs_the_scheduler_only_when_its_login_is_configured</c>). Shutdown must tolerate it: the host disposes
/// without throwing, promptly, and the backplane's Redis connection is still closed.
/// </summary>
[Collection("platform")]
public sealed class RedisBackplaneShutdownTests(PlatformFixture platform)
{
    /// <summary>A TCP relay to the Redis container that can stop answering (client bytes are swallowed, nothing reaches Redis).</summary>
    private sealed class StallingProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly IPEndPoint _target;
        private readonly CancellationTokenSource _stop = new();
        private readonly List<TcpClient> _clients = [];

        public StallingProxy(IPEndPoint target)
        {
            _target = target;
            _listener.Start();
            _ = AcceptAsync();
        }

        public volatile bool Stalled;

        public string Endpoint => $"127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch (Exception) { return; }
                var server = new TcpClient();
                try { await server.ConnectAsync(_target, _stop.Token); }
                catch (Exception) { client.Dispose(); continue; }
                lock (_clients) { _clients.Add(client); _clients.Add(server); }
                _ = PumpAsync(client.GetStream(), server.GetStream(), fromClient: true);
                _ = PumpAsync(server.GetStream(), client.GetStream(), fromClient: false);
            }
        }

        private async Task PumpAsync(NetworkStream from, NetworkStream to, bool fromClient)
        {
            var buffer = new byte[16 * 1024];
            try
            {
                while (!_stop.IsCancellationRequested)
                {
                    var read = await from.ReadAsync(buffer, _stop.Token);
                    if (read == 0) return;
                    if (fromClient && Stalled) continue; // the command never reaches Redis, so no reply ever comes
                    await to.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
                }
            }
            catch (Exception)
            {
                // Closed or stopped.
            }
        }

        public ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            lock (_clients)
                foreach (var c in _clients) c.Dispose();
            _stop.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private IPEndPoint RedisEndPoint()
    {
        var endpoint = platform.Redis.ConnectionString.Split(',')[0];
        var colon = endpoint.LastIndexOf(':');
        var host = endpoint[..colon];
        var address = IPAddress.TryParse(host, out var ip) ? ip : Dns.GetHostAddresses(host).First(a => a.AddressFamily == AddressFamily.InterNetwork);
        return new IPEndPoint(address, int.Parse(endpoint[(colon + 1)..], System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Workers_host_disposes_cleanly_when_redis_stops_answering_the_backplane_unsubscribe()
    {
        await using var proxy = new StallingProxy(RedisEndPoint());
        var host = WorkersHost.CreateBuilder([], new Dictionary<string, string?>
        {
            ["Crm:Unsubscribe:SigningKey"] = ApiFactory.UnsubscribeSigningKey,
            ["Crm:Unsubscribe:PublicBaseUrl"] = "https://api.dealer.example",
            ["ConnectionStrings:App"] = platform.Sql.AppConnectionString,
            ["ConnectionStrings:Relay"] = platform.Sql.RelayConnectionString,
            ["ConnectionStrings:Scheduler"] = platform.Sql.SchedulerConnectionString,
            ["ConnectionStrings:KillSwitch"] = platform.Sql.KillSwitchConnectionString,
            ["Security:Kek:Provider"] = "Local",
            ["Security:AllowLocalKek"] = "true",
            ["RabbitMq:Uri"] = platform.Rabbit.AmqpUri,
            ["Redis:ConnectionString"] = proxy.Endpoint,
            ["Redis:Environment"] = "t" + Guid.NewGuid().ToString("N")[..12],
            // Production's 500 ms: the UNSUBSCRIBE below times out quickly.
            ["Redis:SyncTimeout"] = "00:00:00.500",
            ["Redis:AsyncTimeout"] = "00:00:00.500",
        }).Build();

        // The backplane connects and subscribes (a send goes through it), as it does once anything resolves the hub context.
        var hub = host.Services.GetRequiredService<IHubContext<NotificationsHub>>();
        await hub.Clients.All.SendAsync("ping", "warm-up");

        proxy.Stalled = true;
        var clock = Stopwatch.StartNew();
        var e = Record.Exception(host.Dispose);
        Assert.Null(e);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"dispose took {clock.Elapsed}");
    }
}
