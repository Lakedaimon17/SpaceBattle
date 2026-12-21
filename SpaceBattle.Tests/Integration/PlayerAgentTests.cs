using System.Diagnostics;
using System.Net;
using System.Text.Json;
using SpaceBattle.Lib;
using SpaceBattle.Server;
using static SpaceBattle.Tests.ParticipationHttp;

namespace SpaceBattle.Tests;

public sealed class PlayerAgentTests
{
    private static readonly string Agent = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "agent-path.txt")).Trim();
    internal static string Example(string file) => Path.Combine(Path.GetDirectoryName(Agent)!, "examples", file);

    internal sealed class AgentRun : IDisposable
    {
        private readonly Process _process;
        private readonly Task<string> _errors;
        private readonly string _token;
        private readonly CancellationTokenSource _limit = new(TimeSpan.FromSeconds(45));

        internal AgentRun(ServerHost host, HttpClient player, params (Guid Proposal, string File)[] entries)
        {
            _token = player.DefaultRequestHeaders.Authorization!.Parameter!;
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                ArgumentList = { Agent, player.BaseAddress!.AbsoluteUri,
                    Assert.IsType<WebSocketGameEndpoint>(host.Game).Address.AbsoluteUri }
            };
            foreach (var (proposal, file) in entries)
            {
                start.ArgumentList.Add(proposal.ToString());
                start.ArgumentList.Add(file);
            }
            _process = Process.Start(start)!;
            _errors = _process.StandardError.ReadToEndAsync();
            _process.StandardInput.WriteLine(_token);
            _process.StandardInput.Close();
        }

        internal async Task<JsonElement> Read()
        {
            var line = await _process.StandardOutput.ReadLineAsync(_limit.Token);
            if (line is null) throw new InvalidOperationException(await _errors);
            Assert.DoesNotContain(_token, line);
            return JsonSerializer.Deserialize<JsonElement>(line);
        }

        internal async Task<List<JsonElement>> Finish(int expectedExit = 0)
        {
            var frames = new List<JsonElement>();
            while (await _process.StandardOutput.ReadLineAsync(_limit.Token) is { } line)
            {
                Assert.DoesNotContain(_token, line);
                frames.Add(JsonSerializer.Deserialize<JsonElement>(line));
            }
            await _process.WaitForExitAsync(_limit.Token);
            var errors = await _errors;
            Assert.DoesNotContain(_token, errors);
            Assert.True(_process.ExitCode == expectedExit, $"Exit {_process.ExitCode}: {errors}");
            return frames;
        }

        public void Dispose()
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
                // Kill initiates shutdown. The agent can still hold the verified script open.
                if (!_process.WaitForExit(10000)) throw new TimeoutException("Agent did not exit.");
            }
            _process.Dispose();
            _limit.Dispose();
        }
    }

    internal static async Task<Guid> UploadFile(HttpClient player, string file)
    {
        var language = file.EndsWith(".py") ? "python" : "javascript";
        var body = new { language, source = await File.ReadAllTextAsync(file) };
        return (await Post(player, "/programs", body, HttpStatusCode.Created)).GetProperty("id").GetGuid();
    }

    internal static async Task<Guid> Assign(HttpClient a, HttpClient b, Guid proposal)
    {
        var path = $"/proposals/{proposal}";
        await Post(a, path + "/confirm");
        await Post(b, path + "/confirm");
        return (await Get(a, path)).GetProperty("assignment").GetProperty("gameId").GetGuid();
    }

    private static string? TypeOf(JsonElement message) => message.GetProperty("type").GetString();
    private static long StepOf(JsonElement message) => message.GetProperty("step").GetInt64();
    private static string? Effect(JsonElement state) =>
        Assert.Single(state.GetProperty("outcomes").EnumerateArray()).GetProperty("effect").GetString();

    [Fact]
    public async Task OneProcessKeepsTwoAssignmentsSeparateAndAimsUsingThePublishedCourse()
    {
        await using var host = await ServerHost.StartAsync();
        using var a = Client(host);
        using var b = Client(host);
        var pilot = await Enter(a, "pilot");
        var rival = await Enter(b, "rival");
        var aim = Example("aim.py");
        var skip = Example("skip.js");
        var first = await Propose(a, b, await UploadFile(a, aim), await UploadFile(b, skip));
        var firstGame = await Assign(a, b, first);
        var second = await Propose(a, b, await UploadFile(a, skip), await UploadFile(b, aim));
        var secondGame = await Assign(a, b, second);
        var ship = (await Get(a, $"/proposals/{first}")).GetProperty("assignment").GetProperty("fleet")
            .GetProperty("shipId").GetGuid();
        var pilotId = pilot.GetProperty("playerId").GetString()!;
        // Only the first game is already at tick 1, with its gun one division off target.
        host.Advance(firstGame, new LocalOrder(pilotId, "Rotate", ship));
        using var left = new AgentRun(host, a, (first, aim), (second, skip));
        using var right = new AgentRun(host, b, (first, skip), (second, aim));
        var streams = await Task.WhenAll(left.Finish(), right.Finish());
        foreach (var stream in streams)
        {
            JsonElement[] States(Guid game) => stream.Where(f => TypeOf(f) == "state" &&
                f.GetProperty("gameId").GetGuid() == game).ToArray();
            var one = States(firstGame);
            var two = States(secondGame);
            Assert.Equal(Enumerable.Range(1, 13).Select(i => (long)i), one.Select(StepOf));
            Assert.Equal(Enumerable.Range(0, 6).Select(i => (long)i), two.Select(StepOf));
            Assert.Equal(pilotId, one[^1].GetProperty("battle").GetProperty("outcome").GetProperty("winner").GetString());
            Assert.Equal(rival.GetProperty("playerId").GetString(),
                two[^1].GetProperty("battle").GetProperty("outcome").GetProperty("winner").GetString());
            if (stream == streams[0])
            {
                Assert.Equal(new[] { 1, 2, 3, 4, 5, 6, 7, 0 }, one.Take(8).Select(state =>
                    state.GetProperty("ships")[0].GetProperty("course").GetProperty("numerator").GetInt32()));
                Assert.All(two.Skip(1), state => Assert.Equal("skipped", Effect(state)));
            }
        }
        Assert.Equal(2, (await Get(a, "/me/history")).GetArrayLength());
    }

    [Fact]
    public async Task UnassignedForeignAndMismatchedProgramsNeverOpenAStep()
    {
        await using var host = await ServerHost.StartAsync();
        using var a = Client(host);
        using var b = Client(host);
        using var foreign = Client(host);
        await Enter(a, "pilot");
        await Enter(b, "rival");
        await Enter(foreign, "other");
        var aim = Example("aim.py");
        var proposal = await Propose(a, b, await Upload(a, "print('different version')"), await Upload(b));
        using var pending = new AgentRun(host, a, (proposal, aim));
        Assert.Empty(await pending.Finish(1));
        var game = await Assign(a, b, proposal);
        using var stranger = new AgentRun(host, foreign, (proposal, aim));
        using var mismatch = new AgentRun(host, a, (proposal, aim));
        using var wrongLanguage = new AgentRun(host, a, (proposal, Example("skip.js")));
        foreach (var run in new[] { stranger, mismatch, wrongLanguage })
            Assert.Empty(await run.Finish(1));
        Assert.Equal(1, host.Advance(game).Number);
    }

    [Fact]
    public async Task FailedHungAndInvalidProgramsLeaveTheSeatEmptyAndDisconnectDoesNotStopTheClock()
    {
        var clock = new GameChannelTests.ManualClock();
        await using var host = await ServerHost.StartAsync(channel: new(TimeSpan.FromSeconds(2), clock: clock));
        using var a = Client(host);
        using var b = Client(host);
        await Enter(a, "pilot");
        var rival = await Enter(b, "rival");
        const string broken = """
            import json, sys, time
            request = json.load(sys.stdin)["request"]
            n = request["step"]
            if n == 0:
                sys.exit(1)
            if n == 1:
                time.sleep(60)
            if n == 2:
                print("not JSON")
            if n == 3:
                print(json.dumps(dict(version=1, gameId=request["gameId"], step=n+1, action="Skip")))
            if n == 4:
                print(json.dumps(dict(version=1, gameId=request["gameId"], step=n, action="Fire",
                                      objectId="abcd1234-0000-0000-0000-000000000001", parameters={})))
            if n == 5:
                print("x" * 20000)
            """;
        var proposal = await Propose(a, b, await Upload(a, broken), await Upload(b));
        var game = await Assign(a, b, proposal);
        var file = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}.py");
        await File.WriteAllTextAsync(file, broken);
        try
        {
            using var peer = new GameClient(game, rival.GetProperty("accessToken").GetString()!);
            await peer.Connect(host);
            using (var run = new AgentRun(host, a, (proposal, file)))
            {
                for (var n = 0; n < 6; n++)
                {
                    var state = await run.Read();
                    Assert.Equal("state", TypeOf(state));
                    Assert.Equal(n, StepOf(state));
                    if (n > 0) Assert.Equal("timedOut", Effect(state));
                    Assert.Equal("request", TypeOf(await run.Read()));
                    await peer.Read("state", n);
                    await peer.Read("request", n);
                    await peer.Skip(n);
                    await peer.Read("receipt", n);
                    var error = await run.Read();
                    Assert.Equal("programError", TypeOf(error));
                    Assert.Equal(n == 1 ? "timeout" : "failed", error.GetProperty("code").GetString());
                    clock.Milliseconds += 2000;
                    clock.Wake();
                }
                Assert.Equal("timedOut", Effect(await run.Read()));
            }
            Assert.Equal("skipped", Effect(await peer.Read("state", 6)));
            await peer.Read("request", 6);
            clock.Milliseconds += 2000;
            clock.Wake();
            Assert.Equal("timedOut", Effect(await peer.Read("state", 7)));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public async Task RestartedAgentLeavesAnAlreadyAcceptedAnswerAlone()
    {
        await using var host = await ServerHost.StartAsync();
        using var a = Client(host);
        using var b = Client(host);
        var pilot = await Enter(a, "pilot");
        var opponent = await Enter(b, "rival");
        var skip = Example("skip.js");
        var proposal = await Propose(a, b, await UploadFile(a, skip), await Upload(b));
        var game = await Assign(a, b, proposal);
        using (var old = new GameClient(game, pilot.GetProperty("accessToken").GetString()!))
        {
            await old.Connect(host);
            var ship = (await old.Read("state", 0)).GetProperty("ships")[0].GetProperty("id").GetGuid();
            await old.Read("request", 0);
            await old.Order(0, "Move", ship);
            await old.Read("receipt", 0);
        }
        await Enter(a, "pilot", register: false);
        using var agent = new AgentRun(host, a, (proposal, skip));
        Assert.Equal("state", TypeOf(await agent.Read()));
        Assert.True((await agent.Read()).TryGetProperty("receipt", out _));
        using var peer = new GameClient(game, opponent.GetProperty("accessToken").GetString()!);
        await peer.Connect(host);
        await peer.Skip(0);
        var next = await agent.Read();
        Assert.Equal("state", TypeOf(next));
        Assert.Equal("executed", Effect(next));
        Assert.Equal("request", TypeOf(await agent.Read()));
        Assert.Equal("receipt", TypeOf(await agent.Read()));
    }

    [Fact]
    public async Task BusyRetriesTheSameBytesWithoutStartingTheProgramTwice()
    {
        var clock = new ReadinessTests.PausedClock();
        await using var host = await ServerHost.StartAsync(channel: new(clock: clock, inputCapacity: 1));
        using var a = Client(host);
        using var b = Client(host);
        await Enter(a, "pilot");
        var rival = await Enter(b, "rival");
        const string source = """
            import json, pathlib, sys, time
            request = json.load(sys.stdin)["request"]
            # Exclusive creation makes a second invocation on the same step fail.
            open(__file__ + ".once", "x").close()
            while not pathlib.Path(__file__ + ".go").exists():
                time.sleep(0.01)
            print(json.dumps(dict(version=1, gameId=request["gameId"], step=request["step"], action="Skip")))
            """;
        var proposal = await Propose(a, b, await Upload(a, source), await Upload(b));
        var game = await Assign(a, b, proposal);
        // Make the retried decision the last one so the process exits before file cleanup.
        var fleet = (await Get(a, $"/proposals/{proposal}")).GetProperty("assignment").GetProperty("fleet");
        host.Advance(game, new LocalOrder(fleet.GetProperty("playerId").GetString()!, "Fire",
            fleet.GetProperty("shipId").GetGuid()));
        for (var n = 1; n < 4; n++) host.Advance(game);
        var file = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}.py");
        await File.WriteAllTextAsync(file, source);
        try
        {
            using var peer = new GameClient(game, rival.GetProperty("accessToken").GetString()!);
            await peer.Connect(host);
            await peer.Read("state", 4);
            await peer.Read("request", 4);
            using var agent = new AgentRun(host, a, (proposal, file));
            Assert.Equal("state", TypeOf(await agent.Read()));
            Assert.Equal("request", TypeOf(await agent.Read()));
            clock.Pause = 1;
            await peer.Skip(4);
            await clock.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await File.WriteAllTextAsync(file + ".go", "");
            var error = await agent.Read();
            Assert.Equal("busy", error.GetProperty("code").GetString());
            clock.Release.SetResult();
            JsonElement next;
            do { next = await agent.Read().WaitAsync(TimeSpan.FromSeconds(5)); }
            while (TypeOf(next) == "error" && next.GetProperty("code").GetString() == "busy");
            Assert.Equal("receipt", TypeOf(next));
            Assert.Equal(4, StepOf(next));
            Assert.Equal("skipped", Effect(Assert.Single(await agent.Finish())));
        }
        finally
        {
            clock.Release.TrySetResult();
            File.Delete(file);
            File.Delete(file + ".go");
            File.Delete(file + ".once");
        }
    }

    [Fact]
    public async Task AssignedPythonAndJavaScriptProgramsFinishTheControlDuelDespiteANewerUpload()
    {
        await using var host = await ServerHost.StartAsync();
        using var a = Client(host);
        using var b = Client(host);
        var pilot = await Enter(a, "pilot");
        await Enter(b, "other");
        var aim = Example("aim.py");
        var skip = Example("skip.js");
        var first = await UploadFile(a, aim);
        var proposal = await Propose(a, b, first, await UploadFile(b, skip));
        var newer = await UploadFile(a, skip);
        Assert.Equal(newer, (await Get(a, "/programs/latest")).GetProperty("id").GetGuid());
        var game = await Assign(a, b, proposal);
        using var left = new AgentRun(host, a, (proposal, aim));
        using var right = new AgentRun(host, b, (proposal, skip));
        var streams = await Task.WhenAll(left.Finish(), right.Finish());
        foreach (var stream in streams)
        {
            Assert.All(stream, f => Assert.Equal(game, f.GetProperty("gameId").GetGuid()));
            Assert.Equal(Enumerable.Range(0, 5).SelectMany(_ => new[] { "state", "request", "receipt" }).Append("state"),
                stream.Select(TypeOf));
            var states = stream.Where(f => TypeOf(f) == "state").ToArray();
            Assert.Equal(new long[] { 0, 1, 2, 3, 4, 5 }, states.Select(StepOf));
            Assert.Equal(stream == streams[0] ? "executed" : "skipped", Effect(states[1]));
            Assert.All(states.Skip(2), frame => Assert.Equal("skipped", Effect(frame)));
            var battles = states.Select(f => f.GetProperty("battle")).ToArray();
            Assert.All(battles.Take(5), battle => Assert.Empty(battle.GetProperty("hits").EnumerateArray()));
            Assert.Equal(new[] { 0, 2, 4, 6 }, battles[1..5].Select(battle =>
                Assert.Single(battle.GetProperty("objects").EnumerateObject(),
                    item => item.Value.GetProperty("type").GetString() == "Projectile").Value.GetProperty("position")[0].GetInt32()));
            Assert.Single(battles[5].GetProperty("hits").EnumerateArray());
            Assert.Equal(pilot.GetProperty("playerId").GetString(), battles[5].GetProperty("outcome").GetProperty("winner").GetString());
        }
        Assert.Equal(5, (await Get(a, $"/games/{game}/result")).GetProperty("tickNumber").GetInt32());
        Assert.Single((await Get(b, "/me/history")).EnumerateArray());
        Assert.Equal(1020, (await Get(a, "/ratings"))[0].GetProperty("rating").GetInt32());
    }
}
