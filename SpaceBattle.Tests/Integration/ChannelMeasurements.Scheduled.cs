using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using SpaceBattle.Lib;
using SpaceBattle.Server;

namespace SpaceBattle.Tests;

public sealed partial class ChannelMeasurements
{
    private const int Seats = 8, Seed = 42, PeriodMs = 200, DeadlineMs = 400, LateMs = 450;
    private sealed record Profile(string Name, int Games, int Batch = 8, int Quantum = 8,
        int Input = 8, int Router = 128, bool Mixed = false, bool Burst = false, bool Unlimited = false,
        bool SlowFirst = false);

    // Registration and socket setup are outside the experiment. After Start the clock is real.
    private sealed class SeriesClock : TimeProvider
    {
        private long _origin;
        public long Start()
        {
            var now = Stopwatch.GetTimestamp();
            Volatile.Write(ref _origin, now);
            return now;
        }
        public override long GetTimestamp()
        {
            var start = Volatile.Read(ref _origin);
            return start == 0 ? 0 : Stopwatch.GetTimestamp() - start;
        }
    }

    private sealed record Observation(int Seat, string Effect, double ReceiptMs, double StateMs,
        int Busy, int Repeated, int Closed, int Bytes);
    private sealed record StepSample(int Game, int Step, double StartMs, double PublishedMs,
        double AnswerMs, double[] QueueMs, Observation[] Answers);

    private sealed class Arena : IDisposable
    {
        private readonly JsonGameCodec _codec = new(new GameReplySchema());
        private readonly GameClient[] _clients;
        private readonly Guid[] _ships;
        private readonly string[] _players;
        private readonly int _index;
        private readonly int _offset;
        internal readonly Guid Id;
        internal readonly ConcurrentQueue<SchedulerEvent> Dispatches = new();
        internal readonly List<StepSample> Samples = [];

        internal Arena(PlayerSession[] sessions, IParticipant[] members, Guid[] programs, int index, int offset)
        {
            _index = index;
            _offset = offset;
            var config = new BattleConfiguration(Seats, [new("Victory.LastFleet")]);
            for (var i = 0; i < Seats; i++) members[i].SubmitApplication(programs[i], config);
            var proposal = members[0].GetProposals().Single(p => p.Status == ProposalStatus.Pending).Id;
            foreach (var member in members) member.ConfirmProposal(proposal);
            var roster = members.Select(m => m.GetProposal(proposal).Assignment!).ToArray();
            Id = roster[0].GameId;
            _ships = roster.Select(a => a.Fleet.ShipId).ToArray();
            _players = sessions.Select(s => s.PlayerId).ToArray();
            _clients = sessions.Concat(sessions.Take(2))
                .Select(s => new GameClient(Id, s.AccessToken, TimeSpan.FromMinutes(4))).ToArray();
        }

        public void Dispose()
        {
            foreach (var client in _clients) client.Dispose();
        }

        internal Task Connect(ServerHost host) => Task.WhenAll(_clients.Select(async (client, i) =>
        {
            await client.Connect(host, i < Seats ? "agent" : "observer");
            await client.Read("state", 0);
            Assert.Equal(2048, client.FrameBytes);
            if (i < Seats) await client.Read("request", 0);
        }));

        private byte[] Encode(int seat, int step)
        {
            var reply = seat == Seats - 1 ? new GameReply(Id, step, "Skip")
                : new GameReply(Id, step, "Rotate", _ships[seat], new());
            return WireReply(_codec, reply);
        }

        // A replay or a late answer can return after state + request. Read all three in wire order.
        private async Task<Observation> Answer(int seat, int step, int lateDelay, int repeats, int spread)
        {
            var client = _clients[seat];
            var bytes = Encode(seat, step);
            var late = lateDelay > 0;
            if (late || spread > 0) await Task.Delay(late ? lateDelay : spread);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            ValueTask Send() => client.Socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
            var start = Stopwatch.GetTimestamp();
            await Send();
            var busy = 0;
            var replies = 0;
            var closed = 0;
            var expired = false;
            var request = false;
            string? receipt = null;
            JsonElement outcome = default;
            double receiptMs = 0, stateMs = 0;
            var size = 0;
            while (!request || (!expired && replies < 1 + repeats))
            {
                var message = await client.Receive().WaitAsync(timeout.Token);
                var elapsed = Ms(start);
                switch (message.GetProperty("type").GetString())
                {
                    case "error" when message.GetProperty("code").GetString() == "busy":
                        busy++;
                        // The last attempt was refused. Do not retry an unaccepted answer
                        // past publication while waiting for a closed response.
                        if (replies == 0 && (size != 0 || message.GetProperty("step").GetInt64() > step))
                        {
                            expired = true;
                            break;
                        }
                        await Task.Delay(1, timeout.Token);
                        await Send();
                        break;
                    case "error":
                        Assert.Equal("closed", message.GetProperty("code").GetString());
                        closed++;
                        expired = true;
                        break;
                    case "receipt":
                        var decision = message.GetProperty("receipt");
                        Assert.Equal(step, decision.GetProperty("step").GetInt64());
                        Assert.Equal(Id, decision.GetProperty("gameId").GetGuid());
                        Assert.Equal(_players[seat], decision.GetProperty("playerId").GetString());
                        Assert.Equal("accepted", decision.GetProperty("status").GetString());
                        if (replies++ == 0)
                        {
                            receiptMs = elapsed;
                            receipt = decision.GetRawText();
                        }
                        else Assert.Equal(receipt, decision.GetRawText());
                        if (replies <= repeats) await Send();
                        break;
                    case "state":
                        Assert.Equal(step + 1, message.GetProperty("step").GetInt64());
                        stateMs = elapsed;
                        size = client.FrameBytes;
                        Assert.Equal(2048, size);
                        outcome = Assert.Single(message.GetProperty("outcomes").EnumerateArray());
                        break;
                    case "request":
                        Assert.Equal(step + 1, message.GetProperty("step").GetInt64());
                        request = true;
                        break;
                    default: throw new InvalidDataException(message.GetRawText());
                }
            }

            var effect = outcome.GetProperty("effect").GetString()!;
            if (late) Assert.True(expired);
            if (expired)
            {
                // Retries of busy can exhaust the deadline even for a prompt agent.
                Assert.Equal(0, replies);
                Assert.Equal("timedOut", effect);
                Assert.False(outcome.TryGetProperty("receipt", out _));
            }
            else
            {
                Assert.Equal(1 + repeats, replies);
                Assert.Equal(receipt, outcome.GetProperty("receipt").GetRawText());
                Assert.Equal(seat == Seats - 1 ? "skipped" : "executed", effect);
            }
            return new(seat, effect, receiptMs, stateMs, busy, Math.Max(0, replies - 1), closed, size);
        }

        private async Task<double> Observe(int viewer, int step, long origin)
        {
            var client = _clients[Seats + viewer];
            var state = await client.Read("state", step + 1);
            var time = Ms(origin);
            Assert.Equal(2048, client.FrameBytes);
            Assert.Equal(step + 1, state.GetProperty("battle").GetProperty("number").GetInt64());
            Assert.False(state.TryGetProperty("outcomes", out _));
            return time;
        }

        internal async Task Run(Profile profile, long origin, int untilMs)
        {
            // Fixed phase per game. Never run two steps of the same game concurrently.
            var due = profile.Unlimited ? 0d : PeriodMs * _index / (double)profile.Games;
            for (int step = 0; due < untilMs; step++)
            {
                var delay = due - Ms(origin);
                if (delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay));
                var started = Ms(origin);
                if (started >= untilMs) break;
                var lateDelay = Math.Max(1, (int)(LateMs - (started - (step == 0 ? 0 : Samples[^1].PublishedMs))));
                var peak = profile.Burst && _index == 0;
                var observers = Task.WhenAll(Observe(0, step, origin), Observe(1, step, origin));
                var replies = await Task.WhenAll(Enumerable.Range(0, Seats).Select(seat =>
                {
                    // Across 20 steps each seat has two late replies and one replay.
                    var phase = (step + _offset + seat) % 20;
                    var late = (profile.Mixed && phase % 10 == 0) || (profile.SlowFirst && _index == 0 && seat == 0);
                    var repeats = peak ? 12 : profile.Mixed && phase == 5 ? 1 : 0;
                    return Answer(seat, step, late ? lateDelay : 0, repeats, peak || profile.Unlimited ? 0 : seat * 3);
                }));
                var published = (await observers).Min();
                var turns = Dispatches.ToArray();
                Dispatches.Clear();
                Assert.NotEmpty(turns);
                Assert.Equal(replies.Any(a => a.Effect == "timedOut") ? DispatchReason.Deadline : DispatchReason.Answers,
                    turns[0].Reason);
                Assert.All(turns.Skip(1), t => Assert.Equal(DispatchReason.Continuation, t.Reason));
                Samples.Add(new(_index, step, started, published, turns[0].AnswerWait.TotalMilliseconds,
                    turns.Select(t => t.QueueWait.TotalMilliseconds).ToArray(), replies));
                due = profile.Unlimited || peak ? 0 : Math.Max(due + PeriodMs, started);
            }
        }
    }

    private static byte[] WireReply(JsonGameCodec codec, GameReply reply)
    {
        var bytes = codec.Encode(reply);
        var length = bytes.Length;
        Assert.InRange(length, 1, 256);
        Array.Resize(ref bytes, 256);
        bytes.AsSpan(length).Fill((byte)' ');
        return bytes;
    }

    private static void CheckTraffic(ChannelTraffic t, GameChannelOptions channel, Observation[] all)
    {
        var timeouts = all.Count(a => a.Effect == "timedOut");
        Assert.Equal(all.Length - timeouts + all.Sum(a => a.Closed + a.Busy + a.Repeated), t.Offered);
        Assert.Equal(t.Offered - t.Busy, t.Delivered);
        Assert.Equal(t.Admitted, t.Delivered);
        Assert.Equal(t.Busy, t.RouterBusy + t.GameBusy + t.WorkerBusy);
        Assert.Equal(all.Sum(a => a.Busy), t.Busy);
        Assert.Equal(all.Sum(a => a.Repeated), t.Repeated);
        Assert.Equal(all.Length - timeouts, t.Accepted);
        Assert.Equal(t.Accepted, t.Executed + t.Rejected + t.Skipped);
        Assert.Equal(all.Count(a => a.Effect == "executed"), t.Executed);
        Assert.Equal(all.Count(a => a.Effect == "skipped"), t.Skipped);
        // During drain a game with no more offers can already reach another silent deadline.
        Assert.True(t.TimedOut >= timeouts);
        Assert.Equal(0, (t.TimedOut - timeouts) % Seats);
        Assert.Equal(0, t.OutputFull);
        Assert.InRange(t.PeakRouter, 1, channel.RouterCapacity);
        Assert.InRange(t.PeakInput, 1, channel.InputCapacity);
        Assert.InRange(t.PeakWorker, 1, channel.WorkerCapacity);
        Assert.InRange(t.PeakAlarms, 0, channel.WorkerCapacity);
        Assert.InRange(t.PeakAnswers, 1, Seats);
        Assert.InRange(t.PeakCommands, 1, channel.CommandCapacity);
        Assert.InRange(t.PeakTurns, 1, channel.CommandCapacity);
        Assert.InRange(t.PeakReady, 1, channel.ReadyCapacity);
        Assert.InRange(t.PeakReserved, t.PeakReady, channel.ReadyCapacity);
        Assert.InRange(t.PeakOutput, 1, channel.Capacity);
    }

    private static object Summarize(Profile profile, StepSample[] measured, ChannelTraffic traffic,
        int warmupMs, int measureMs, double elapsedMs, int run)
    {
        var answers = measured.SelectMany(s => s.Answers).ToArray();
        var accepted = answers.Where(a => a.Effect != "timedOut").ToArray();
        var repeats = answers.Sum(a => a.Repeated);
        var busy = answers.Sum(a => a.Busy);
        var delivered = accepted.Length + repeats + answers.Sum(a => a.Closed);
        var executed = accepted.Count(a => a.Effect == "executed");
        var skipped = accepted.Count(a => a.Effect == "skipped");
        var rejected = accepted.Length - executed - skipped;
        var timeouts = answers.Length - accepted.Length;
        var games = measured.GroupBy(s => s.Game).Select(g =>
        {
            var times = g.Select(s => s.PublishedMs - warmupMs).ToArray();
            return new
            {
                game = g.Key, steps = times.Length, firstMs = times[0], lastMs = times[^1],
                maxGapMs = times.Zip(times.Skip(1), (a, b) => b - a).DefaultIfEmpty().Max(),
                inWindow = times.Count(t => t <= measureMs)
            };
        }).ToArray();
        Assert.Equal(profile.Games, games.Length);
        Assert.All(games, game => Assert.True(game.inWindow > 0));
        if (profile.Burst || profile.SlowFirst)
        {
            var hot = measured.Where(s => s.Game == 0).ToArray();
            Assert.All(games.Skip(1), game => Assert.Contains(measured, s => s.Game == game.game &&
                s.PublishedMs > hot[0].StartMs && s.PublishedMs < hot[^1].PublishedMs));
        }
        double Rate(int count) => Math.Round(count * 1000d / measureMs, 2);
        return new
        {
            profile, run, seed = Seed, warmupMs, measureMs, drainMs = Math.Max(0, elapsedMs - warmupMs - measureMs),
            workers = 2, seats = Seats, observers = 2, periodMs = PeriodMs, deadlineMs = DeadlineMs, lateMs = LateMs,
            commandCapacity = 64, readyCapacity = 64, workerCapacity = 64, outputCapacity = 64,
            runtime = RuntimeInformation.FrameworkDescription, os = RuntimeInformation.OSDescription,
            arch = RuntimeInformation.ProcessArchitecture.ToString(), cpu = Environment.ProcessorCount,
            processor = Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER"),
            server = typeof(ServerHost).Assembly.GetName().Version, client = typeof(GameClient).Assembly.GetName().Version,
            replyBytes = 256, stateBytes = answers.Max(a => a.Bytes), games, traffic,
            counts = new { offered = delivered + busy, delivered, accepted = accepted.Length, executed,
                rejected, skipped, timeouts, repeats, busy, closed = answers.Sum(a => a.Closed),
                receipts = accepted.Length + repeats, states = answers.Length, observerStates = measured.Length * 2,
                requests = answers.Length, reconnects = 0 },
            perSecond = new { offered = Rate(delivered + busy), delivered = Rate(delivered),
                accepted = Rate(accepted.Length), executed = Rate(executed), rejected = Rate(rejected),
                skipped = Rate(skipped), timeouts = Rate(timeouts), repeats = Rate(repeats), busy = Rate(busy) },
            receiptMs = Percentiles(accepted.Select(a => a.ReceiptMs)),
            publishedMs = Percentiles(accepted.Select(a => a.StateMs)),
            answerMs = Percentiles(measured.Select(s => s.AnswerMs)),
            queueMs = Percentiles(measured.SelectMany(s => s.QueueMs))
        };
    }

    private async Task Measure(Profile profile, int warmupMs, int measureMs, int run, string? directory)
    {
        var clock = new SeriesClock();
        var channel = new GameChannelOptions(TimeSpan.FromMilliseconds(DeadlineMs), clock: clock,
            inputCapacity: profile.Input, routerCapacity: profile.Router);
        var games = new Dictionary<Guid, Arena>();
        await using var host = await ServerHost.StartAsync(() =>
        {
            Endpoints.RegisterGame(exchange => new WebSocketGameEndpoint(exchange, 2048));
            Scheduling.RegisterQuantum(profile.Quantum, TimeSpan.MaxValue);
            Scheduling.RegisterWorkers(2, profile.Batch, turn =>
            {
                if (turn.Reason != DispatchReason.Idle) games[turn.GameId].Dispatches.Enqueue(turn);
            });
        }, channel);
        try
        {
            var api = Assert.IsType<HttpParticipationEndpoint>(host.Participation).Api;
            var sessions = Enumerable.Range(0, Seats).Select(i =>
            {
                var name = $"pilot{i}";
                api.Register(name, "test-pass");
                return api.Login(name, "test-pass");
            }).ToArray();
            var members = sessions.Select(api.For).ToArray();
            var programs = members.Select(m => m.UploadProgram("python", "pass").Id).ToArray();
            var rng = new Random(Seed);
            for (var i = 0; i < profile.Games; i++)
            {
                var arena = new Arena(sessions, members, programs, i, rng.Next(20));
                games.Add(arena.Id, arena);
            }
            foreach (var arena in games.Values) await arena.Connect(host);
            var origin = clock.Start();
            await Task.WhenAll(games.Values.Select(g => g.Run(profile, origin, warmupMs + measureMs)));
            var elapsed = Ms(origin);
            var t = host.Traffic;
            var all = games.Values.SelectMany(g => g.Samples).ToArray();
            CheckTraffic(t, channel, all.SelectMany(s => s.Answers).ToArray());
            var summary = Summarize(profile, all.Where(s => s.StartMs >= warmupMs).ToArray(),
                t, warmupMs, measureMs, elapsed, run);
            var json = JsonSerializer.Serialize(summary);
            output.WriteLine(json);
            if (directory is null) return;
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"{profile.Name}-{run}");
            await using (var stream = new GZipStream(File.Create(path + ".json.gz"), CompressionLevel.Fastest))
                await JsonSerializer.SerializeAsync(stream, all);
            await File.WriteAllTextAsync(path + ".json", json);
        }
        finally
        {
            foreach (var game in games.Values) game.Dispose();
        }
    }

    [Fact]
    public async Task ScheduledLoad()
    {
        var directory = Environment.GetEnvironmentVariable("SPACEBATTLE_S4_OUTPUT");
        if (string.IsNullOrEmpty(directory))
        {
            await Measure(new("smoke", 2, Quantum: 2), 500, 1000, 1, null);
            return;
        }

        var profiles = new List<Profile>
        {
            new("route", 32),
            new("control", 32), new("mixed", 32, Mixed: true),
            new("slow", 32, SlowFirst: true), new("tight", 32, Router: 1),
            new("peak", 32, Input: 4, Burst: true), new("global", 32, Router: 4),
            new("batch2", 32, Batch: 2), new("quantum2", 32, Quantum: 2),
            new("input4", 32, Input: 4), new("peak8", 32, Burst: true)
        };
        foreach (var count in new[] { 2, 4, 8, 16, 32, 64, 96, 128 })
            profiles.Add(new($"saturation{count}", count, Unlimited: true));
        var selected = Environment.GetEnvironmentVariable("SPACEBATTLE_S4_PROFILES")!.Split(',');
        int Setting(string name) => int.Parse(Environment.GetEnvironmentVariable("SPACEBATTLE_S4_" + name)!);
        foreach (var name in selected)
        {
            var profile = profiles.Single(p => p.Name == name);
            for (int n = 1; n <= Setting("RUNS"); n++)
            {
                if (name == "route")
                    await RouteSeries(profile.Games, Setting("WARMUP"), Setting("DURATION"), n, directory);
                else await Measure(profile, Setting("WARMUP"), Setting("DURATION"), n, directory);
            }
        }
    }
}
