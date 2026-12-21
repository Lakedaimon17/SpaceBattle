using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SpaceBattle.Lib;
using SpaceBattle.Server;
using Xunit.Abstractions;
using Duel = SpaceBattle.Tests.GameChannelTests.Duel;

namespace SpaceBattle.Tests;

// Small R5 loopback profile. Assert conservation and progress, never a machine-specific rate.
public sealed partial class ChannelMeasurements(ITestOutputHelper output)
{
    [Fact]
    public async Task ScheduledStateUsesTheRequestedWireSize()
    {
        await using var host = await ServerHost.StartAsync(() =>
        {
            Scheduling.RegisterWorkers(2);
            Endpoints.RegisterGame(exchange => new WebSocketGameEndpoint(exchange, 2048));
        });
        var duel = new Duel(host);
        using var pilot = new GameClient(duel.Game, duel.A.AccessToken);
        await pilot.Connect(host);
        await pilot.State(0, duel.Ship);
        Assert.Equal(2048, pilot.FrameBytes);
    }

    private const int Warmup = 2, Steps = 20;
    private static double Ms(long start) => Stopwatch.GetElapsedTime(start).TotalMilliseconds;

    private sealed record Answer(JsonElement Receipt, long Sent, double ReceiptMs, int Bytes, int Busy);
    private sealed record Sample(Answer Answer, double PublishedMs, string Effect, int StateBytes);

    private sealed class Match(Duel duel) : IDisposable
    {
        private readonly GameClient _left = new(duel.Game, duel.A.AccessToken);
        private readonly GameClient _right = new(duel.Game, duel.B.AccessToken);
        private readonly GameClient _one = new(duel.Game, duel.A.AccessToken);
        private readonly GameClient _two = new(duel.Game, duel.B.AccessToken);
        private readonly JsonGameCodec _codec = new(new GameReplySchema());
        internal readonly List<Sample> Samples = [];
        internal readonly List<double> Times = [];
        internal int Replays, ReplayBusy, Timeouts, Observations;

        internal async Task Connect(ServerHost host)
        {
            await Task.WhenAll(_left.Connect(host), _right.Connect(host),
                _one.Connect(host, "observer"), _two.Connect(host, "observer"));
            foreach (var client in new[] { _left, _right })
            {
                await client.Read("state", 0);
                await client.Read("request", 0);
            }
            await _one.Public(0);
            await _two.Public(0);
            for (var n = 0; n < Warmup; n++) await Round(n, false, 0);
            Samples.Clear();
            Times.Clear();
            Observations = 0;
        }

        private async Task<Answer> Submit(GameClient client, GameReply reply)
        {
            var bytes = _codec.Encode(reply);
            var sent = Stopwatch.GetTimestamp();
            for (var busy = 0; ; busy++)
            {
                await client.Socket.SendAsync(bytes.AsMemory(), System.Net.WebSockets.WebSocketMessageType.Text,
                    true, CancellationToken.None);
                var frame = await client.Receive();
                if (frame.GetProperty("type").GetString() == "error")
                {
                    Assert.Equal("busy", frame.GetProperty("code").GetString());
                    await Task.Delay(1);
                    continue;
                }
                Assert.Equal("receipt", frame.GetProperty("type").GetString());
                Assert.Equal(reply.Step, frame.GetProperty("step").GetInt64());
                var receipt = frame.GetProperty("receipt");
                Assert.Equal("accepted", receipt.GetProperty("status").GetString());
                return new(receipt, sent, Ms(sent), bytes.Length, busy);
            }
        }

        private static async Task<(JsonElement Battle, Sample? Sample)> ReadState(GameClient client, int n, Task<Answer>? pending)
        {
            var answer = pending is null ? null : await pending;
            var state = await client.Read("state", n + 1);
            var received = Stopwatch.GetTimestamp();
            var outcome = Assert.Single(state.GetProperty("outcomes").EnumerateArray());
            var effect = outcome.GetProperty("effect").GetString()!;
            Sample? sample = null;
            if (answer is null)
            {
                Assert.Equal("timedOut", effect);
                Assert.False(outcome.TryGetProperty("receipt", out _));
            }
            else
            {
                Assert.Equal(answer.Receipt.GetRawText(), outcome.GetProperty("receipt").GetRawText());
                sample = new(answer, Stopwatch.GetElapsedTime(answer.Sent, received).TotalMilliseconds,
                    effect, Encoding.UTF8.GetByteCount(state.GetRawText()));
            }
            var battle = state.GetProperty("battle");
            var finished = battle.GetProperty("outcome").GetProperty("isFinished").GetBoolean();
            Assert.Equal(n + 1 == Warmup + Steps, finished);
            if (!finished) await client.Read("request", n + 1);
            return (battle, sample);
        }

        internal async Task Run(bool mixed, long start)
        {
            for (int n = Warmup; n < Warmup + Steps; n++) await Round(n, mixed, start);
        }

        private async Task Round(int n, bool mixed, long start)
        {
            // Spend the fuel on step 0. Eight turns restore the original course before the shot.
            const int fire = Warmup + Steps - 5;
            var action = n == fire ? "Fire" : n % 2 == 0 ? "Move" : "Rotate";
            var reply = new GameReply(duel.Game, n, action, duel.Ship, new());
            var left = Submit(_left, reply);
            if (!mixed) await left;
            // Reissue a receipt before the other seat is filled, keeping one effect per step.
            if (mixed && (n - Warmup) % 5 == 0)
            {
                var original = await left;
                var duplicate = await Submit(_left, reply);
                Assert.Equal(original.Receipt.GetRawText(), duplicate.Receipt.GetRawText());
                Replays++;
                ReplayBusy += duplicate.Busy;
                await Task.Delay(25);
            }
            var first = ReadState(_left, n, left);
            bool silence = mixed && n == Warmup + Steps - 1;
            var second = ReadState(_right, n, silence ? null : Submit(_right, new(duel.Game, n, "Skip")));
            var a = await first;
            var b = await second;
            Assert.Equal(a.Battle.GetRawText(), b.Battle.GetRawText());
            Assert.Equal(a.Battle.GetRawText(), (await _one.Public(n + 1)).GetRawText());
            Assert.Equal(a.Battle.GetRawText(), (await _two.Public(n + 1)).GetRawText());
            Observations += 2;
            if (n >= Warmup) Times.Add(Ms(start));
            Assert.Equal(action == "Move" && n > 0 ? "rejected" : "executed", a.Sample!.Effect);
            if (n + 1 == Warmup + Steps)
            {
                Assert.Single(a.Battle.GetProperty("hits").EnumerateArray());
                Assert.Equal(duel.A.PlayerId, a.Battle.GetProperty("outcome").GetProperty("winner").GetString());
            }
            Samples.Add(a.Sample);
            if (b.Sample is null) Timeouts++;
            else
            {
                Assert.Equal("skipped", b.Sample.Effect);
                Samples.Add(b.Sample);
            }
        }

        public void Dispose()
        {
            _left.Dispose();
            _right.Dispose();
            _one.Dispose();
            _two.Dispose();
        }
    }

    private static object Percentiles(IEnumerable<double> source)
    {
        var sorted = source.Order().ToArray();
        double At(double p) => Math.Round(sorted[(int)Math.Ceiling(sorted.Length * p) - 1], 3);
        return new { p50 = At(.50), p95 = At(.95), p99 = At(.99) };
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Loopback(bool mixed)
    {
        var channel = new GameChannelOptions(TimeSpan.FromSeconds(2), capacity: 16, inputCapacity: 1);
        await using var host = await ServerHost.StartAsync(channel: channel);
        var fuel = new RuleDescriptor("FuelMovement", ("Cost", "4"));
        var duel = new Duel(host, null, fuel);
        using var a = new Match(duel);
        using var b = new Match(new Duel(host, duel, fuel));
        await Task.WhenAll(a.Connect(host), b.Connect(host));
        var before = host.Traffic;
        var start = Stopwatch.GetTimestamp();
        await Task.WhenAll(a.Run(mixed, start), b.Run(false, start));
        var seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        var after = host.Traffic;
        var samples = a.Samples.Concat(b.Samples).ToArray();
        var accepted = after.Accepted - before.Accepted;
        var delivered = after.Admitted - before.Admitted;
        var busy = after.Busy - before.Busy;
        var repeats = a.Replays + b.Replays;
        var proposed = samples.Length + repeats + samples.Sum(s => s.Answer.Busy) + a.ReplayBusy + b.ReplayBusy;
        var executed = samples.Count(s => s.Effect == "executed");
        var skipped = samples.Count(s => s.Effect == "skipped");
        var rejected = samples.Count(s => s.Effect == "rejected");
        var timeouts = a.Timeouts + b.Timeouts;
        Assert.Equal(proposed, delivered + busy);
        Assert.Equal(delivered, accepted + repeats);
        Assert.Equal(accepted, executed + skipped + rejected);
        Assert.Equal(mixed ? 1 : 0, timeouts);
        Assert.Equal(4 * Steps, accepted + timeouts);
        Assert.Equal(accepted, samples.Select(s => s.Answer.Receipt.GetRawText()).Distinct().Count());
        Assert.InRange(after.PeakInput, 1, channel.InputCapacity);
        Assert.InRange(after.PeakOutput, 1, channel.Capacity);
        Assert.Equal(4 * Steps, a.Observations + b.Observations);
        double Rate(long count) => Math.Round(count / seconds, 2);
        object Progress(Match m) => new
        {
            steps = m.Times.Count, lastMs = m.Times.Last(),
            maxGapMs = m.Times.Zip(m.Times.Prepend(0), (next, prev) => next - prev).Max()
        };
        output.WriteLine(JsonSerializer.Serialize(new
        {
            mixed, seconds, warmup = Warmup, games = 2, players = 2, observers = 2, steps = Steps,
            runtime = RuntimeInformation.FrameworkDescription, cpu = Environment.ProcessorCount,
            channel.InputCapacity, channel.Capacity, channel.Window, after.PeakInput, after.PeakOutput,
            proposed, delivered, accepted, executed, rejected, skipped, timeouts, repeats, busy,
            observerFrames = a.Observations + b.Observations,
            perSecond = new { proposed = Rate(proposed), delivered = Rate(delivered), accepted = Rate(accepted),
                executed = Rate(executed), rejected = Rate(rejected), skipped = Rate(skipped),
                timeouts = Rate(timeouts), repeats = Rate(repeats), busy = Rate(busy) },
            receiptMs = Percentiles(samples.Select(s => s.Answer.ReceiptMs)),
            publishedMs = Percentiles(samples.Select(s => s.PublishedMs)),
            replyBytes = samples.Select(s => s.Answer.Bytes).Distinct().Order(),
            stateBytes = new[] { samples.Min(s => s.StateBytes), samples.Max(s => s.StateBytes) },
            gameA = Progress(a), gameB = Progress(b)
        }));
    }

    [Fact]
    public async Task RouteWithoutTick()
    {
        await using var host = await ServerHost.StartAsync();
        var duel = new Duel(host);
        using var agent = new GameClient(duel.Game, duel.A.AccessToken);
        await agent.Connect(host);
        await agent.Read("state", 0);
        await agent.Read("request", 0);
        await agent.Skip(0);
        var original = await agent.Read("receipt", 0);
        const int count = 500;
        var start = Stopwatch.GetTimestamp();
        for (int i = 0; i < count; i++)
        {
            await agent.Skip(0);
            Assert.Equal(original.GetRawText(), (await agent.Read("receipt", 0)).GetRawText());
        }
        var seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        Assert.Equal(count + 1, host.Traffic.Admitted);
        Assert.Equal(1, host.Traffic.Accepted);
        output.WriteLine(JsonSerializer.Serialize(new { repeats = count, seconds, roundTripsPerSecond = count / seconds }));
    }
}
