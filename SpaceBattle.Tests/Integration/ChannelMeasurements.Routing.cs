using System.Diagnostics;
using System.IO.Compression;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using SpaceBattle.Lib;
using SpaceBattle.Server;
using Duel = SpaceBattle.Tests.GameChannelTests.Duel;

namespace SpaceBattle.Tests;

public sealed partial class ChannelMeasurements
{
    [Fact]
    public Task ScheduledRoutingWithoutTick() => RouteSeries(2, 100, 300, 1, null);

    // Keep the second seat empty. One cached receipt per game, one outstanding request per socket.
    private async Task RouteSeries(int games, int warmupMs, int measureMs, int run, string? directory)
    {
        var turns = 0;
        var clock = new SeriesClock();
        await using var host = await ServerHost.StartAsync(() =>
        {
            Scheduling.RegisterWorkers(2, observe: evt =>
            {
                if (evt.Reason != DispatchReason.Idle) Interlocked.Increment(ref turns);
            });
            Scheduling.RegisterQuantum(8, TimeSpan.MaxValue);
        }, new(TimeSpan.FromMilliseconds(warmupMs + measureMs + 30000), clock: clock));

        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        var codec = new JsonGameCodec(new GameReplySchema());
        var clients = new List<GameClient>();
        var exchanges = new List<Func<Task<string>>>();
        var originals = new List<string>();
        Duel? previous = null;
        try
        {
            for (var i = 0; i < games; i++)
            {
                var game = previous = new Duel(host, previous);
                var client = new GameClient(game.Game, game.A.AccessToken, TimeSpan.FromMinutes(4));
                clients.Add(client);
                await client.Connect(host);
                await client.Read("state", 0);
                await client.Read("request", 0);
                var bytes = WireReply(codec, new(game.Game, 0, "Skip"));
                async Task<string> Exchange()
                {
                    await client.Socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, limit.Token);
                    var frame = await client.Read("receipt", 0);
                    return frame.GetProperty("receipt").GetRawText();
                }
                originals.Add(await Exchange());
                exchanges.Add(Exchange);
            }

            var start = clock.Start();
            var results = await Task.WhenAll(exchanges.Select(async (exchange, i) =>
            {
                var times = new List<double>();
                var warmupCount = 0;
                while (true)
                {
                    var sent = Stopwatch.GetTimestamp();
                    var elapsed = Stopwatch.GetElapsedTime(start, sent).TotalMilliseconds;
                    if (elapsed >= warmupMs + measureMs) break;
                    var receipt = await exchange();
                    var latency = Ms(sent);
                    Assert.Equal(originals[i], receipt);
                    if (elapsed >= warmupMs) times.Add(latency);
                    else warmupCount++;
                }
                return new { game = i, warmupCount, times };
            }));
            var elapsedMs = Ms(start);
            var traffic = host.Traffic;
            var samples = results.SelectMany(s => s.times).ToArray();
            Assert.Equal(0, turns);
            Assert.Equal(0, traffic.Busy);
            Assert.Equal(games, traffic.Accepted);
            Assert.Equal(samples.Length + results.Sum(s => s.warmupCount), traffic.Repeated);
            Assert.Equal(traffic.Accepted + traffic.Repeated, traffic.Delivered);
            Assert.Equal(traffic.Offered, traffic.Delivered);
            Assert.Equal(0, traffic.Executed + traffic.Rejected + traffic.Skipped + traffic.TimedOut);
            Assert.All(results, s => Assert.NotEmpty(s.times));
            var rate = Math.Round(samples.Length * 1000d / measureMs, 2);
            var json = JsonSerializer.Serialize(new
            {
                profile = new { Name = "route", Games = games, Batch = 8, Quantum = 8 },
                runtime = RuntimeInformation.FrameworkDescription, cpu = Environment.ProcessorCount,
                os = RuntimeInformation.OSDescription,
                server = typeof(ServerHost).Assembly.GetName().Version, client = typeof(GameClient).Assembly.GetName().Version,
                warmupMs, measureMs, drainMs = elapsedMs - warmupMs - measureMs, run, workers = 2,
                replyBytes = 256, connections = games, traffic, turns, repeats = samples.Length,
                perSecond = new { offered = rate, delivered = rate, accepted = 0, executed = 0, repeats = rate },
                receiptMs = Percentiles(samples)
            });
            output.WriteLine(json);
            if (directory is null) return;
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"route-{run}");
            await using (var stream = new GZipStream(File.Create(path + ".json.gz"), CompressionLevel.Fastest))
                await JsonSerializer.SerializeAsync(stream, results);
            await File.WriteAllTextAsync(path + ".json", json);
        }
        finally
        {
            foreach (var client in clients) client.Dispose();
        }
    }
}
