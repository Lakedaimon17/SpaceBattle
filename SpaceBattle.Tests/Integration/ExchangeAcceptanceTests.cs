using System.Net.WebSockets;
using System.Text.Json;
using SpaceBattle.Lib;
using SpaceBattle.Server;
using Xunit.Abstractions;
using static SpaceBattle.Tests.ObserverTests;
using static SpaceBattle.Tests.ParticipationHttp;
using static SpaceBattle.Tests.PlayerAgentTests;

namespace SpaceBattle.Tests;

public sealed class ExchangeAcceptanceTests(ITestOutputHelper output)
{
    // Independent assignment and local driver. Compare positions by type, not generated IDs.
    private static async Task<List<ObserverFrame>> Control()
    {
        await using var host = await ServerHost.StartAsync();
        var duel = new GameChannelTests.Duel(host);
        using var watch = duel.Exchange.Subscribe(duel.A, duel.Game, GameRole.Observer);
        var frames = new List<ObserverFrame>();
        for (var n = 0; n <= 5; n++)
        {
            if (n == 1) host.Advance(duel.Game, new LocalOrder(duel.A.PlayerId, "Fire", duel.Ship));
            if (n > 1) host.Advance(duel.Game);
            frames.Add(GameChannelTests.Take(watch, GameMessageType.State, n).Battle!);
        }
        Assert.Equal(duel.A.PlayerId, frames[^1].Outcome.Winner);
        Assert.Equal(duel.Target, Assert.Single(frames.SelectMany(f => f.Hits)).Target);
        return frames;
    }

    private static void CheckAgent(List<JsonElement> messages, Guid game, string player, Guid ship,
        List<JsonElement> snapshots, bool shooter)
    {
        var stream = new Queue<JsonElement>(messages);
        JsonElement Next(string type, int step)
        {
            var frame = stream.Dequeue();
            Assert.Equal(game, frame.GetProperty("gameId").GetGuid());
            Assert.Equal(type, frame.GetProperty("type").GetString());
            Assert.Equal(step, frame.GetProperty("step").GetInt64());
            return frame;
        }

        JsonElement previous = default;
        for (var n = 0; n < snapshots.Count; n++)
        {
            var state = Next("state", n);
            var battle = state.GetProperty("battle");
            foreach (var key in new[] { "objects", "hits", "outcome" })
                Assert.Equal(snapshots[n].GetProperty(key).GetRawText(), battle.GetProperty(key).GetRawText());
            var outcomes = state.GetProperty("outcomes").EnumerateArray();
            if (n == 0) Assert.Empty(outcomes);
            else
            {
                var report = Assert.Single(outcomes);
                Assert.Equal(previous.GetRawText(), report.GetProperty("receipt").GetRawText());
                Assert.Equal(shooter && n == 1 ? "executed" : "skipped", report.GetProperty("effect").GetString());
            }
            if (n == snapshots.Count - 1) break;
            Assert.Equal(ship, Assert.Single(state.GetProperty("ships").EnumerateArray()).GetProperty("id").GetGuid());
            Next("request", n);
            previous = Next("receipt", n).GetProperty("receipt");
            Assert.Equal("accepted", previous.GetProperty("status").GetString());
            Assert.Equal(player, previous.GetProperty("playerId").GetString());
            Assert.Equal(n, previous.GetProperty("step").GetInt64());
        }
        Assert.Empty(stream);
    }

    [Fact]
    public async Task AssignedProgramsAndBothObserversMatchTheLocalDuelAndHttpResult()
    {
        var control = await Control();
        await using var host = await ServerHost.StartAsync();
        using var a = Client(host);
        using var b = Client(host);
        var pilot = await Enter(a, "pilot");
        var rival = await Enter(b, "rival");
        var winner = pilot.GetProperty("playerId").GetString()!;
        var opponent = rival.GetProperty("playerId").GetString()!;
        var aim = Example("aim.py");
        var skip = Example("skip.js");
        var proposal = await Propose(a, b, await UploadFile(a, aim), await UploadFile(b, skip));
        var game = await Assign(a, b, proposal);
        async Task<Guid> Ship(HttpClient player)
        {
            var assignment = (await Get(player, $"/proposals/{proposal}")).GetProperty("assignment");
            Assert.Equal(game, assignment.GetProperty("gameId").GetGuid());
            return assignment.GetProperty("fleet").GetProperty("shipId").GetGuid();
        }
        var shooter = await Ship(a);
        var target = await Ship(b);

        var address = Assert.IsType<WebSocketGameEndpoint>(host.Game).Address;
        var token = pilot.GetProperty("accessToken").GetString()!;
        using var console = new Viewer(address, game, token, "console");
        using var web = new Viewer(address, game, token, "browser");
        var page = new Uri(await web.Read());
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var browser = new ClientWebSocket();
        browser.Options.SetRequestHeader("Origin", page.GetLeftPart(UriPartial.Authority));
        await browser.ConnectAsync(new UriBuilder(new Uri(page, "stream")) { Scheme = "ws" }.Uri, limit.Token);

        // Both readers must see tick zero before either program can advance the network game.
        var snapshots = new List<JsonElement>();
        async Task Observe(int n)
        {
            var line = await console.Read();
            var frame = await ReadBrowser(browser, limit.Token);
            snapshots.Add(frame);
            Assert.Equal(game, frame.GetProperty("gameId").GetGuid());
            Assert.Equal(n, frame.GetProperty("number").GetInt64());
            Assert.Contains($"game={game} tick={n} hits={control[n].Hits.Length} ", line);
            var objects = frame.GetProperty("objects").EnumerateObject().ToArray();
            var expected = control[n].Objects.Values.Select(o => (o.Type, o.Position[0], o.Position[1]));
            var actual = objects.Select(o => (o.Value.GetProperty("type").GetString()!,
                o.Value.GetProperty("position")[0].GetInt32(), o.Value.GetProperty("position")[1].GetInt32()));
            Assert.Equal(expected.Order(), actual.Order());
            foreach (var obj in objects)
            {
                var position = obj.Value.GetProperty("position");
                Assert.Contains($"{obj.Value.GetProperty("type")} {obj.Name} ({position[0]},{position[1]})", line);
            }
            var hits = frame.GetProperty("hits");
            Assert.Equal(control[n].Hits.Length, hits.GetArrayLength());
            var outcome = frame.GetProperty("outcome");
            Assert.Equal(control[n].Outcome.IsFinished, outcome.GetProperty("isFinished").GetBoolean());
            if (control[n].Outcome.IsFinished)
            {
                Assert.Equal(target, Assert.Single(hits.EnumerateArray()).GetProperty("target").GetGuid());
                Assert.Equal(winner, outcome.GetProperty("winner").GetString());
                Assert.Contains($"winner={winner}", line);
                Assert.Contains($"-> {target}", line);
            }
            output.WriteLine(line);
        }
        await Observe(0);
        using var left = new AgentRun(host, a, (proposal, aim));
        using var right = new AgentRun(host, b, (proposal, skip));
        var streams = await Task.WhenAll(left.Finish(), right.Finish());
        for (var n = 1; n < control.Count; n++) await Observe(n);
        await console.Finished();
        CheckAgent(streams[0], game, winner, shooter, snapshots, true);
        CheckAgent(streams[1], game, opponent, target, snapshots, false);
        Assert.Equal(10, host.Traffic.Accepted);

        foreach (var client in new[] { a, b })
        {
            var result = await Get(client, $"/games/{game}/result");
            Assert.Equal(control[^1].Number, result.GetProperty("tickNumber").GetInt64());
            Assert.Equal(winner, result.GetProperty("outcome").GetProperty("winner").GetString());
            Assert.Equal(result.GetRawText(), Assert.Single((await Get(client, "/me/history")).EnumerateArray()).GetRawText());
            var ratings = await Get(client, "/ratings");
            Assert.Equal([winner, opponent], ratings.EnumerateArray().Select(row => row.GetProperty("playerId").GetString()));
            Assert.Equal([1020, 980], ratings.EnumerateArray().Select(row => row.GetProperty("rating").GetInt32()));
        }
        output.WriteLine("10 accepted, one result per player, ratings 1020/980.");
    }
}
