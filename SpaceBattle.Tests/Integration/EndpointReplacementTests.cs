using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using SpaceBattle.Lib;
using SpaceBattle.Server;
using Xunit.Abstractions;
using static SpaceBattle.Tests.ParticipationHttp;

namespace SpaceBattle.Tests;

public sealed class EndpointReplacementTests(ITestOutputHelper output)
{
    private const int Capacity = 4;
    private static Task<ServerHost> WithLocalGame() =>
        ServerHost.StartAsync(() => Endpoints.RegisterGame(exchange => new InMemoryGameEndpoint(exchange)),
            new(capacity: Capacity));

    internal sealed class TestParticipationEndpoint(IParticipationApi api) : IParticipationEndpoint
    {
        public Task StartAsync() => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        internal PlayerSession SignUp(string name)
        {
            api.Register(name, "test-pass");
            return api.Login(name, "test-pass");
        }

        internal IParticipant Player(string token) => api.For(api.Authenticate(token));
    }

    private static Task<ServerHost> WithLocalParticipation() =>
        ServerHost.StartAsync(() => Endpoints.RegisterParticipation(api => new TestParticipationEndpoint(api)),
            new(capacity: Capacity));

    [Fact]
    public async Task ReplacementsRejectForeignTokensAndStoppingOneHostLeavesItsNeighborRunning()
    {
        await using var standard = await ServerHost.StartAsync();
        await using var local = await WithLocalGame();
        await using var other = await WithLocalParticipation();
        var game = Assert.IsType<InMemoryGameEndpoint>(local.Game);
        var api = Assert.IsType<TestParticipationEndpoint>(other.Participation);
        using var pilot = Client(standard);
        var token = (await Enter(pilot, "pilot")).GetProperty("accessToken").GetString()!;
        Assert.Throws<UnauthorizedAccessException>(() => game.Subscribe(token, Guid.NewGuid(), GameRole.Observer));
        Assert.Throws<UnauthorizedAccessException>(() => api.Player(token));
        var session = api.SignUp("pilot");
        await local.StopAsync();
        Assert.Throws<ObjectDisposedException>(() => game.Subscribe(token, Guid.NewGuid(), GameRole.Observer));
        Assert.Empty(api.Player(session.AccessToken).GetHistory());
        await other.StopAsync();
        Assert.Empty((await Get(pilot, "/me/history")).EnumerateArray());
    }

    internal sealed class LocalClient(Guid game, IGameSubscription subscription) : IDuelClient
    {
        // Compare typed publications with exactly the same assertions as WebSocket frames.
        private static readonly JsonSerializerOptions Json = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
        };

        public async Task<JsonElement> Read(string type, long step)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var message = await subscription.Messages.ReadAsync(timeout.Token);
            Assert.Equal(game, message.GameId);
            Assert.Equal(step, message.Step);
            var frame = JsonSerializer.SerializeToElement(message, Json);
            Assert.Equal(type, frame.GetProperty("type").GetString());
            return frame;
        }

        public Task Skip(long step)
        {
            subscription.Submit(new GameReply(game, step, "Skip"));
            return Task.CompletedTask;
        }

        public Task Order(long step, string action, Guid objectId)
        {
            subscription.Submit(new GameReply(game, step, action, objectId, new OrderParameters()));
            return Task.CompletedTask;
        }

        public void Dispose() => subscription.Dispose();
    }

    private sealed record Player(string Id, string Token, Guid Ship);
    private sealed record Duel(Guid Game, Player Pilot, Player Opponent, string ObserverToken);

    [Fact]
    public async Task EachReplacementPreservesTheControlDuelWhileAllThreeHostsAreLive()
    {
        await using var standard = await ServerHost.StartAsync(channel: new(capacity: Capacity));
        await using var localGame = await WithLocalGame();
        await using var localParticipation = await WithLocalParticipation();
        var endpoint = Assert.IsType<InMemoryGameEndpoint>(localGame.Game);
        var api = Assert.IsType<TestParticipationEndpoint>(localParticipation.Participation);

        var runs = await Task.WhenAll(
            RunHttp(standard, duel => PlayOnline(standard, duel)),
            RunHttp(localGame, duel => PlayLocally(endpoint, duel)),
            RunWithTestParticipation(localParticipation, api));
        Assert.Equal(runs[0], runs[1]);
        Assert.Equal(runs[0], runs[2]);
        foreach (var host in new[] { standard, localGame, localParticipation })
        {
            Assert.Equal(10, host.Traffic.Accepted);
            Assert.Equal(Capacity, host.Traffic.PeakOutput);
            output.WriteLine($"{host.Game.GetType().Name} + {host.Participation.GetType().Name}: {host.Traffic}");
        }
        foreach (var tick in runs[0]) output.WriteLine(tick.ToString());
    }

    private static async Task<Tick[]> RunHttp(ServerHost host, Func<Duel, Task<Tick[]>> play)
    {
        using var a = Client(host);
        using var b = Client(host);
        using var third = Client(host);
        var first = await Enter(a, "pilot");
        var second = await Enter(b, "opponent");
        var watcher = await Enter(third, "observer");
        var path = $"/proposals/{await Propose(a, b, await Upload(a), await Upload(b))}";
        await Post(a, path + "/confirm");
        await Post(b, path + "/confirm");
        var own = (await Get(a, path)).GetProperty("assignment");
        var other = (await Get(b, path)).GetProperty("assignment");
        var game = own.GetProperty("gameId").GetGuid();
        Assert.Equal(game, other.GetProperty("gameId").GetGuid());
        static Player Seat(JsonElement session, JsonElement assignment) => new(
            session.GetProperty("playerId").GetString()!, session.GetProperty("accessToken").GetString()!,
            assignment.GetProperty("fleet").GetProperty("shipId").GetGuid());
        var duel = new Duel(game, Seat(first, own), Seat(second, other), watcher.GetProperty("accessToken").GetString()!);
        var ticks = await play(duel);

        var result = $"/games/{game}/result";
        await Get(third, result, HttpStatusCode.NotFound);
        foreach (var client in new[] { a, b })
        {
            var final = await Get(client, result);
            Assert.Equal(5, final.GetProperty("tickNumber").GetInt64());
            Assert.Equal(duel.Pilot.Id, final.GetProperty("outcome").GetProperty("winner").GetString());
            Assert.Equal(final.GetRawText(), Assert.Single((await Get(client, "/me/history")).EnumerateArray()).GetRawText());
        }
        var ratings = await Get(a, "/ratings");
        Assert.Equal(1020, ratings[0].GetProperty("rating").GetInt32());
        Assert.Equal(980, ratings[2].GetProperty("rating").GetInt32());
        return ticks;
    }

    private async Task<Tick[]> RunWithTestParticipation(ServerHost host, TestParticipationEndpoint api)
    {
        var pilot = api.SignUp("pilot");
        var opponent = api.SignUp("opponent");
        var watcher = api.SignUp("observer");
        var a = api.Player(pilot.AccessToken);
        var b = api.Player(opponent.AccessToken);
        foreach (var player in new[] { a, b })
            player.SubmitApplication(player.UploadProgram("python", "pass").Id,
                new BattleConfiguration(2, [new("Victory.LastFleet")]));
        var id = Assert.Single(a.GetProposals()).Id;
        a.ConfirmProposal(id);
        b.ConfirmProposal(id);
        var own = a.GetProposal(id).Assignment!;
        var other = b.GetProposal(id).Assignment!;
        Assert.Equal(own.GameId, other.GameId);
        var duel = new Duel(own.GameId, new(pilot.PlayerId, pilot.AccessToken, own.Fleet.ShipId),
            new(opponent.PlayerId, opponent.AccessToken, other.Fleet.ShipId), watcher.AccessToken);
        var ticks = await PlayOnline(host, duel);

        Assert.Throws<UnauthorizedAccessException>(() => api.Player(watcher.AccessToken).GetResult(duel.Game));
        foreach (var player in new[] { a, b })
        {
            var final = player.GetResult(duel.Game);
            Assert.Equal(5, final.TickNumber);
            Assert.Equal(BattleOutcome.Victory(pilot.PlayerId), final.Outcome);
            Assert.Equal(final, Assert.Single(player.GetHistory()));
        }
        Assert.Equal([1020, 1000, 980], a.GetRatingTable().Select(entry => entry.Rating));
        return ticks;
    }

    private async Task<Tick[]> PlayOnline(ServerHost host, Duel duel)
    {
        // Stall the actual subscription, independently of buffering in the OS socket.
        var exchange = Assert.IsType<WebSocketGameEndpoint>(host.Game).Exchange;
        using var slow = exchange.Subscribe(exchange.Authenticate(duel.ObserverToken), duel.Game, GameRole.Observer);
        using var outsider = new GameClient(duel.Game, duel.ObserverToken);
        outsider.Socket.Options.CollectHttpResponseDetails = true;
        await Assert.ThrowsAsync<WebSocketException>(() => outsider.Connect(host));
        Assert.Equal(HttpStatusCode.NotFound, outsider.Socket.HttpStatusCode);
        using var observer = new GameClient(duel.Game, duel.ObserverToken);
        using var left = new GameClient(duel.Game, duel.Pilot.Token);
        using var right = new GameClient(duel.Game, duel.Opponent.Token);
        await observer.Connect(host, "observer");
        await Task.WhenAll(left.Connect(host), right.Connect(host));
        using var resumed = new GameClient(duel.Game, duel.Pilot.Token);
        return await Play(duel, left, right, observer, slow, async () =>
        {
            await resumed.Connect(host, lastSeen: 4);
            return resumed;
        });
    }

    private async Task<Tick[]> PlayLocally(InMemoryGameEndpoint endpoint, Duel duel)
    {
        Assert.Throws<UnauthorizedAccessException>(() =>
            endpoint.Subscribe(duel.ObserverToken, duel.Game, GameRole.Agent));
        LocalClient Connect(string token, GameRole role) =>
            new(duel.Game, endpoint.Subscribe(token, duel.Game, role));
        using var observer = Connect(duel.ObserverToken, GameRole.Observer);
        using var left = Connect(duel.Pilot.Token, GameRole.Agent);
        using var right = Connect(duel.Opponent.Token, GameRole.Agent);
        using var slow = endpoint.Subscribe(duel.ObserverToken, duel.Game, GameRole.Observer);
        return await Play(duel, left, right, observer, slow, () => Task.FromResult<IDuelClient>(
            new LocalClient(duel.Game, endpoint.Subscribe(duel.Pilot.Token, duel.Game, GameRole.Agent, lastSeen: 4))));
    }

    // IDs and deadlines belong to a single host. Compare game effects across independent assignments.
    private sealed record Tick(long Number, int? ShotX, int Hits, string? First, string? Second, bool Won);

    private static async Task<string?> ReadAgent(IDuelClient client, Player player, JsonElement battle)
    {
        var n = battle.GetProperty("number").GetInt64();
        var frame = await client.Read("state", n);
        Assert.Equal(battle.GetRawText(), frame.GetProperty("battle").GetRawText());
        if (!battle.GetProperty("outcome").GetProperty("isFinished").GetBoolean())
        {
            var ship = Assert.Single(frame.GetProperty("ships").EnumerateArray());
            Assert.Equal(player.Ship, ship.GetProperty("id").GetGuid());
            await client.Read("request", n);
        }
        var outcomes = frame.GetProperty("outcomes");
        if (n == 0)
        {
            Assert.Empty(outcomes.EnumerateArray());
            return null;
        }
        var report = Assert.Single(outcomes.EnumerateArray());
        var receipt = report.GetProperty("receipt");
        Assert.Equal(player.Id, receipt.GetProperty("playerId").GetString());
        Assert.Equal(n - 1, receipt.GetProperty("step").GetInt64());
        return report.GetProperty("effect").GetString();
    }

    private static async Task<string?> RecoverFinal(Duel duel, IDuelClient left, JsonElement battle,
        Func<Task<IDuelClient>> reconnect)
    {
        // The observer has seen the final tick, but the pilot never read the last receipt.
        left.Dispose();
        using var resumed = await reconnect();
        var final = await resumed.Read("state", 5);
        Assert.Equal(battle.GetRawText(), final.GetProperty("battle").GetRawText());
        var restored = final.GetProperty("receipt");
        Assert.Equal(duel.Pilot.Id, restored.GetProperty("playerId").GetString());
        Assert.Equal(4, restored.GetProperty("step").GetInt64());
        var outcome = Assert.Single(final.GetProperty("outcomes").EnumerateArray());
        Assert.Equal(restored.GetRawText(), outcome.GetProperty("receipt").GetRawText());
        await resumed.Skip(4);
        Assert.Equal(restored.GetRawText(), (await resumed.Read("receipt", 4)).GetProperty("receipt").GetRawText());
        await resumed.Order(0, "Fire", duel.Pilot.Ship);
        Assert.Equal(duel.Pilot.Id, (await resumed.Read("receipt", 0)).GetProperty("receipt").GetProperty("playerId").GetString());
        await resumed.Skip(0);
        Assert.Equal("conflict", (await resumed.Read("error", 5)).GetProperty("code").GetString());
        return outcome.GetProperty("effect").GetString();
    }

    private async Task FirstStep(Duel duel, IDuelClient left, IDuelClient right, IDuelClient observer)
    {
        async Task Reject(IDuelClient client, string attempt, string expected)
        {
            var code = (await client.Read("error", 0)).GetProperty("code").GetString();
            output.WriteLine($"{duel.Game} N=0 {attempt}: {code}");
            Assert.Equal(expected, code);
        }

        await observer.Skip(0);
        await Reject(observer, "observer", "forbidden");
        await left.Order(0, "Fire", duel.Opponent.Ship);
        await Reject(left, "foreign ship", "forbidden");
        await left.Order(1, "Fire", duel.Pilot.Ship);
        await Reject(left, "Fire N=1", "future");
        await left.Order(0, "Fire", duel.Pilot.Ship);
        var first = await left.Read("receipt", 0);
        await left.Order(0, "Fire", duel.Pilot.Ship);
        var duplicate = await left.Read("receipt", 0);
        Assert.Equal(first.GetRawText(), duplicate.GetRawText());
        await left.Skip(0);
        await Reject(left, "replace Fire", "conflict");
        await right.Skip(0);
        var second = await right.Read("receipt", 0);
        foreach (var (frame, player) in new[] { (first, duel.Pilot), (duplicate, duel.Pilot), (second, duel.Opponent) })
        {
            var receipt = frame.GetProperty("receipt");
            Assert.Equal("accepted", receipt.GetProperty("status").GetString());
            Assert.Equal(player.Id, receipt.GetProperty("playerId").GetString());
            output.WriteLine(receipt.GetRawText());
        }
    }

    private async Task<Tick[]> Play(Duel duel, IDuelClient left, IDuelClient right, IDuelClient observer,
        IGameSubscription slow, Func<Task<IDuelClient>> reconnect)
    {
        var ticks = new List<Tick>();
        Guid? projectile = null;
        for (var n = 0; n <= 5; n++)
        {
            var visible = await observer.Read("state", n);
            Assert.False(visible.TryGetProperty("ships", out _));
            Assert.False(visible.TryGetProperty("outcomes", out _));
            var battle = visible.GetProperty("battle");
            Assert.Equal(duel.Game, battle.GetProperty("gameId").GetGuid());
            Assert.Equal(n, battle.GetProperty("number").GetInt64());
            var objects = battle.GetProperty("objects");
            Assert.Equal(n switch { 0 => 2, 5 => 1, _ => 3 }, objects.EnumerateObject().Count());
            int? shotX = null;
            if (n is > 0 and < 5)
            {
                var shot = Assert.Single(objects.EnumerateObject(), o => o.Value.GetProperty("type").GetString() == "Projectile");
                projectile ??= Guid.Parse(shot.Name);
                Assert.Equal(projectile, Guid.Parse(shot.Name));
                shotX = shot.Value.GetProperty("position")[0].GetInt32();
                Assert.Equal(2 * (n - 1), shotX);
            }
            var hits = battle.GetProperty("hits");
            var won = battle.GetProperty("outcome").GetProperty("isFinished").GetBoolean();
            Assert.Equal(n == 5, won);
            if (won)
            {
                var hit = Assert.Single(hits.EnumerateArray());
                Assert.Equal(projectile, hit.GetProperty("projectile").GetGuid());
                Assert.Equal(duel.Opponent.Ship, hit.GetProperty("target").GetGuid());
                Assert.Equal(duel.Pilot.Id, battle.GetProperty("outcome").GetProperty("winner").GetString());
            }
            else Assert.Empty(hits.EnumerateArray());

            var first = won ? await RecoverFinal(duel, left, battle, reconnect)
                : await ReadAgent(left, duel.Pilot, battle);
            var second = await ReadAgent(right, duel.Opponent, battle);
            ticks.Add(new Tick(n, shotX, hits.GetArrayLength(), first, second, won));
            if (n == 0)
            {
                await FirstStep(duel, left, right, observer);
                continue;
            }
            Assert.Equal(n == 1 ? "executed" : "skipped", first);
            Assert.Equal("skipped", second);
            if (won) break;
            await Task.WhenAll(left.Skip(n), right.Skip(n));
            foreach (var (client, player) in new[] { (left, duel.Pilot), (right, duel.Opponent) })
            {
                if (n == 4 && client == left) continue;
                var receipt = (await client.Read("receipt", n)).GetProperty("receipt");
                Assert.Equal("accepted", receipt.GetProperty("status").GetString());
                Assert.Equal(player.Id, receipt.GetProperty("playerId").GetString());
            }
        }
        Assert.True(slow.Disconnected.IsCancellationRequested);
        for (var n = 0; n < Capacity; n++)
        {
            Assert.True(slow.Messages.TryRead(out var buffered));
            Assert.Equal(n, buffered.Battle!.Number);
        }
        await slow.Messages.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        return ticks.ToArray();
    }
}
