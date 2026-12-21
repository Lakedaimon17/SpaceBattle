using System.Buffers;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using SpaceBattle.Lib;
using SpaceBattle.Server;

namespace SpaceBattle.Tests;

internal interface IDuelClient : IDisposable
{
    Task<JsonElement> Read(string type, long step);
    Task Skip(long step);
    Task Order(long step, string action, Guid objectId);
}

internal sealed class GameClient(Guid game, string token, TimeSpan? timeout = null) : IDuelClient
{
    internal readonly ClientWebSocket Socket = new();
    private readonly CancellationTokenSource _deadline = new(timeout ?? TimeSpan.FromSeconds(15));
    private readonly byte[] _buffer = new byte[32768];
    internal int FrameBytes { get; private set; }

    internal async Task Connect(ServerHost host, string role = "agent", long? lastSeen = null)
    {
        var endpoint = Assert.IsType<WebSocketGameEndpoint>(host.Game);
        Socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
        var resume = lastSeen.HasValue ? $"&lastSeen={lastSeen}" : "";
        await Socket.ConnectAsync(new Uri(endpoint.Address, $"games/{game:D}?role={role}{resume}"), _deadline.Token);
    }

    public async Task<JsonElement> Read(string type, long step)
    {
        var data = await Receive();
        Assert.Equal(type, data.GetProperty("type").GetString());
        Assert.Equal(step, data.GetProperty("step").GetInt64());
        return data;
    }

    internal async Task<JsonElement> Receive()
    {
        var bytes = _buffer;
        var offset = 0;
        ValueWebSocketReceiveResult frame;
        do
        {
            frame = await Socket.ReceiveAsync(bytes.AsMemory(offset), _deadline.Token);
            Assert.Equal(WebSocketMessageType.Text, frame.MessageType);
            offset += frame.Count;
        } while (!frame.EndOfMessage);
        FrameBytes = offset;
        var data = JsonSerializer.Deserialize<JsonElement>(bytes.AsSpan(0, offset));
        Assert.Equal(1, data.GetProperty("version").GetInt32());
        Assert.Equal(game, data.GetProperty("gameId").GetGuid());
        Assert.DoesNotContain(token, data.GetRawText());
        return data;
    }

    internal Task Send(object reply) => Socket.SendAsync(new ArraySegment<byte>(
        JsonSerializer.SerializeToUtf8Bytes(reply)), WebSocketMessageType.Text, true, _deadline.Token);

    internal async Task Error(long step, string code)
    {
        var frame = await Read("error", step);
        Assert.Equal(code, frame.GetProperty("code").GetString());
        Assert.Equal(5, frame.EnumerateObject().Count());
    }

    internal async Task<JsonElement> Public(long step)
    {
        var frame = await Read("state", step);
        Assert.Equal(5, frame.EnumerateObject().Count());
        var battle = frame.GetProperty("battle");
        foreach (var item in battle.GetProperty("objects").EnumerateObject())
            Assert.Equal(["type", "position"], item.Value.EnumerateObject().Select(p => p.Name));
        return battle;
    }

    public Task Skip(long step) => Send(new { version = 1, gameId = game, step, action = "Skip" });
    public Task Order(long step, string action, Guid objectId) =>
        Send(new { version = 1, gameId = game, step, action, objectId, parameters = new { } });

    internal async Task<JsonElement> State(long step, Guid ship)
    {
        var frame = await Read("state", step);
        Assert.Equal(ship, Assert.Single(frame.GetProperty("ships").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal(step, frame.GetProperty("battle").GetProperty("number").GetInt64());
        return frame;
    }

    public void Dispose()
    {
        Socket.Dispose();
        _deadline.Dispose();
    }
}

public sealed class GameChannelTests
{
    private static PlayerSession Enter(IParticipationApi api, string name)
    {
        api.Register(name, "test-pass");
        return api.Login(name, "test-pass");
    }

    internal sealed class Duel
    {
        internal readonly PlayerSession A, B;
        internal readonly Guid Game, Ship, Target;
        internal readonly IParticipationApi Api;
        internal readonly IGameExchange Exchange;

        internal Duel(ServerHost host, Duel? previous = null, params RuleDescriptor[] rules)
            : this(Assert.IsType<HttpParticipationEndpoint>(host.Participation).Api,
                Assert.IsType<WebSocketGameEndpoint>(host.Game).Exchange, previous, rules) { }

        internal Duel(IParticipationApi api, IGameExchange exchange, Duel? previous = null, params RuleDescriptor[] rules)
        {
            Api = api;
            Exchange = exchange;
            A = previous?.A ?? Enter(Api, "pilot");
            B = previous?.B ?? Enter(Api, "opponent");
            var a = Api.For(A);
            var b = Api.For(B);
            foreach (var p in new[] { a, b })
                p.SubmitApplication(p.UploadProgram("python", "pass").Id,
                    new BattleConfiguration(2, [new("Victory.LastFleet"), .. rules]));
            var id = Assert.Single(a.GetProposals(), p => p.Status == ProposalStatus.Pending).Id;
            a.ConfirmProposal(id);
            b.ConfirmProposal(id);
            var first = a.GetProposal(id).Assignment!;
            Game = first.GameId;
            Ship = first.Fleet.ShipId;
            Target = b.GetProposal(id).Assignment!.Fleet.ShipId;
        }
    }

    [Fact]
    public async Task TwoAgentsSeeTheirStateBeforeTheRequestAndAdvanceExactlyOnce()
    {
        await using var host = await ServerHost.StartAsync();
        var duel = new Duel(host);
        using var a = new GameClient(duel.Game, duel.A.AccessToken);
        using var b = new GameClient(duel.Game, duel.B.AccessToken);
        await Task.WhenAll(a.Connect(host), b.Connect(host));
        await a.State(0, duel.Ship);
        await b.State(0, duel.Target);
        foreach (var client in new[] { a, b })
            Assert.InRange((await client.Read("request", 0)).GetProperty("remainingMs").GetInt64(), 1, 30000);

        await Task.WhenAll(a.Order(0, "Move", duel.Ship), b.Skip(0));
        foreach (var client in new[] { a, b })
        {
            var receipt = (await client.Read("receipt", 0)).GetProperty("receipt");
            Assert.Equal("accepted", receipt.GetProperty("status").GetString());
            var own = client == a ? duel.A : duel.B;
            Assert.Equal(own.PlayerId, receipt.GetProperty("playerId").GetString());
            var frame = await client.State(1, client == a ? duel.Ship : duel.Target);
            var objects = frame.GetProperty("battle").GetProperty("objects");
            Assert.Equal(1, objects.GetProperty(duel.Ship.ToString()).GetProperty("position")[0].GetInt32());
            var outcome = Assert.Single(frame.GetProperty("outcomes").EnumerateArray());
            Assert.Equal(receipt.GetRawText(), outcome.GetProperty("receipt").GetRawText());
            Assert.Equal(client == a ? "executed" : "skipped", outcome.GetProperty("effect").GetString());
            await client.Read("request", 1);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InactiveStopRejectsOnlyItsOrderAndKeepsBothAgentsConnected(bool scheduled)
    {
        await using var host = await ServerHost.StartAsync(scheduled ? () => Scheduling.RegisterRoundRobin() : null);
        var duel = new Duel(host);
        using var a = new GameClient(duel.Game, duel.A.AccessToken);
        using var b = new GameClient(duel.Game, duel.B.AccessToken);
        await Task.WhenAll(a.Connect(host), b.Connect(host));
        await a.State(0, duel.Ship);
        await b.State(0, duel.Target);

        // First stop without a start, then repeat a successful stop on a later step.
        string[] actions = ["Stop", "Start", "Stop", "Stop"];
        for (var step = 0; step < actions.Length; step++)
        {
            await a.Read("request", step);
            await b.Read("request", step);
            await a.Send(new { version = 1, gameId = duel.Game, step, action = actions[step],
                objectId = duel.Ship, parameters = new { action = "Move" } });
            var receipt = (await a.Read("receipt", step)).GetProperty("receipt");
            await b.Order(step, "Move", duel.Target);
            await b.Read("receipt", step);
            var own = await a.State(step + 1, duel.Ship);
            var peer = await b.State(step + 1, duel.Target);
            var outcome = Assert.Single(own.GetProperty("outcomes").EnumerateArray());
            Assert.Equal(receipt.GetRawText(), outcome.GetProperty("receipt").GetRawText());
            if (step is 0 or 3)
            {
                Assert.Equal("rejected", outcome.GetProperty("effect").GetString());
                Assert.Equal("ruleRejected", outcome.GetProperty("reason").GetString());
            }
            else Assert.Equal("executed", outcome.GetProperty("effect").GetString());
            Assert.Equal("executed", Assert.Single(peer.GetProperty("outcomes").EnumerateArray())
                .GetProperty("effect").GetString());
            var target = peer.GetProperty("battle").GetProperty("objects").GetProperty(duel.Target.ToString());
            Assert.Equal(7 - step, target.GetProperty("position")[0].GetInt32());
        }
        await a.Read("request", actions.Length);
        await b.Read("request", actions.Length);
    }

    [Fact]
    public async Task UpgradeHidesForeignAndMissingAssignmentsAndRejectsAmbiguousRoles()
    {
        await using var host = await ServerHost.StartAsync();
        var duel = new Duel(host);
        var outsider = Enter(duel.Api, "third");
        var endpoint = Assert.IsType<WebSocketGameEndpoint>(host.Game);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        async Task Reject(string path, HttpStatusCode expected)
        {
            using var socket = new ClientWebSocket();
            socket.Options.CollectHttpResponseDetails = true;
            socket.Options.SetRequestHeader("Authorization", "Bearer " + outsider.AccessToken);
            await Assert.ThrowsAsync<WebSocketException>(() =>
                socket.ConnectAsync(new Uri(endpoint.Address, path), deadline.Token));
            Assert.Equal(expected, socket.HttpStatusCode);
        }
        var path = "/games/" + duel.Game;
        await Reject(path + "?role=agent", HttpStatusCode.NotFound);
        await Reject(path + "?role=agent&lastSeen=0", HttpStatusCode.NotFound);
        foreach (var value in new[] { "", "-1", "1.5", "9223372036854775808", "0&lastSeen=1", "0&extra=a" })
            await Reject(path + "?role=observer&lastSeen=" + value, HttpStatusCode.BadRequest);
        await Reject($"/games/{Guid.NewGuid()}?role=agent", HttpStatusCode.NotFound);
        await Reject($"/games/{Guid.NewGuid()}?role=observer", HttpStatusCode.NotFound);
        foreach (var url in new[] { "/?role=agent", "/server", "/games/no", "/games/" + new string('z', 36),
            "/games/" + Guid.Empty, path, path + "?role=pilot", path + "?role=observer&role=agent",
            path + "?role=agent&playerId=pilot", path + "?role=observer&gameId=other" })
            await Reject(url, HttpStatusCode.BadRequest);
        Assert.Throws<ArgumentOutOfRangeException>(() => duel.Exchange.Subscribe(duel.A, duel.Game, (GameRole)99));
    }

    [Fact]
    public async Task PublicViewAndInvalidOrdersExposeNoPrivateFieldsAndLeaveBothSeatsFree()
    {
        await using var host = await ServerHost.StartAsync();
        var duel = new Duel(host);
        var stranger = Enter(duel.Api, "spectator");
        using var observer = new GameClient(duel.Game, stranger.AccessToken);
        await observer.Connect(host, "observer");
        var before = await observer.Public(0);
        Assert.DoesNotContain(duel.A.PlayerId, before.GetRawText());
        await observer.Skip(0);
        await observer.Error(0, "forbidden");

        using var a = new GameClient(duel.Game, duel.A.AccessToken);
        using var b = new GameClient(duel.Game, duel.B.AccessToken);
        await a.Connect(host);
        await b.Connect(host);
        var initial = await a.State(0, duel.Ship);
        Assert.Equal(before.GetRawText(), initial.GetProperty("battle").GetRawText());
        await a.Read("request", 0);
        await b.State(0, duel.Target);
        await b.Read("request", 0);
        await a.Send(new { version = 1, gameId = duel.Game, step = 0, action = "Skip", playerId = duel.B.PlayerId });
        await a.Error(0, "invalid_reply");
        await a.Order(0, "Move", duel.Target);
        await a.Error(0, "forbidden");
        await a.Send(new { version = 1, gameId = duel.Game, step = 0, action = "Refuel", objectId = duel.Ship,
            parameters = new { targetId = duel.Target, amount = 1 } });
        await a.Error(0, "invalid_reply");
        await a.Skip(1);
        await a.Error(0, "future");
        await a.Order(0, "Rotate", duel.Ship);
        var receipt = await a.Read("receipt", 0);
        await a.Order(0, "Rotate", duel.Ship);
        Assert.Equal(receipt.GetRawText(), (await a.Read("receipt", 0)).GetRawText());
        await a.Skip(0);
        await a.Error(0, "conflict");
        await observer.Order(0, "Move", duel.Target);
        await observer.Error(0, "forbidden");
        await b.Order(0, "Move", duel.Target);
        await b.Read("receipt", 0);
        var after = await observer.Public(1);
        var next = await a.State(1, duel.Ship);
        Assert.Equal(after.GetRawText(), next.GetProperty("battle").GetRawText());
        Assert.Equal(1, next.GetProperty("ships")[0].GetProperty("course").GetProperty("numerator").GetInt32());
        Assert.Equal(7, after.GetProperty("objects").GetProperty(duel.Target.ToString()).GetProperty("position")[0].GetInt32());
        await a.Read("request", 1);
        await a.Skip(0);
        await a.Error(1, "conflict");
        await a.Order(0, "Rotate", duel.Ship);
        Assert.Equal(receipt.GetRawText(), (await a.Read("receipt", 0)).GetRawText());
    }

    [Fact]
    public async Task IdenticalShipAddressesAreLocalToTheSubscribedBattle()
    {
        await using var host = await ServerHost.StartAsync();
        var first = new Duel(host, null, new RuleDescriptor("Ammunition"));
        var second = new Duel(host, first);
        Assert.NotEqual(first.Game, second.Game);
        Assert.Equal(first.Ship, second.Ship);
        using var a = new GameClient(first.Game, first.A.AccessToken);
        using var b = new GameClient(second.Game, second.A.AccessToken);
        await Task.WhenAll(a.Connect(host), b.Connect(host));
        await a.State(0, first.Ship);
        await b.State(0, second.Ship);
        foreach (var client in new[] { a, b }) await client.Read("request", 0);
        await a.Send(new { version = 1, gameId = second.Game, step = 0, action = "Move",
            objectId = second.Ship, parameters = new { } });
        await a.Error(0, "forbidden");
        using var right = new GameClient(second.Game, second.B.AccessToken);
        await right.Connect(host);
        await right.State(0, second.Target);
        await right.Read("request", 0);
        await right.Skip(0);
        await right.Read("receipt", 0);
        await b.Order(0, "Fire", second.Ship);
        await b.Read("receipt", 0);
        var other = await b.State(1, second.Ship);
        using var left = new GameClient(first.Game, first.B.AccessToken);
        await left.Connect(host);
        await left.State(0, first.Target);
        await left.Read("request", 0);
        await left.Skip(0);
        await left.Read("receipt", 0);
        await a.Order(0, "Fire", first.Ship);
        await a.Read("receipt", 0);
        var shot = await a.State(1, first.Ship);
        Assert.Equal(3, shot.GetProperty("battle").GetProperty("objects").EnumerateObject().Count());
        Assert.Equal(3, other.GetProperty("battle").GetProperty("objects").EnumerateObject().Count());
        Assert.Equal(2, shot.GetProperty("ships")[0].GetProperty("ammo").GetInt32());
        Assert.Equal(3, other.GetProperty("ships")[0].GetProperty("ammo").GetInt32());
    }

    private sealed class CountingCodec : IGameCodec
    {
        private readonly JsonGameCodec _json = new(new GameReplySchema());
        public int Calls;
        public GameReply Decode(ReadOnlySequence<byte> message)
        {
            Interlocked.Increment(ref Calls);
            return _json.Decode(message);
        }
        public byte[] Encode(GameReply reply) => _json.Encode(reply);
    }

    [Fact]
    public async Task FragmentsAreBoundedBeforeTheConfiguredCodecAndCloseIsAcknowledged()
    {
        var codec = new CountingCodec();
        await using var host = await ServerHost.StartAsync(() => GameCodecs.Register(() => codec));
        var duel = new Duel(host);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var bytes = codec.Encode(new(duel.Game, 0, "Skip"));
        var padding = Enumerable.Repeat((byte)' ', JsonGameCodec.DefaultMaxBytes - bytes.Length).ToArray();
        foreach (var status in new[] { WebSocketCloseStatus.InvalidMessageType, WebSocketCloseStatus.MessageTooBig,
                     WebSocketCloseStatus.NormalClosure })
        {
            using var client = new GameClient(duel.Game, duel.A.AccessToken);
            await client.Connect(host);
            await client.State(0, duel.Ship);
            await client.Read("request", 0);
            var socket = client.Socket;
            if (status == WebSocketCloseStatus.InvalidMessageType)
                await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Binary, true, timeout.Token);
            else
            {
                await socket.SendAsync(padding.AsMemory(), WebSocketMessageType.Text, false, timeout.Token);
                await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text,
                    status == WebSocketCloseStatus.NormalClosure, timeout.Token);
                if (status == WebSocketCloseStatus.NormalClosure)
                {
                    await client.Read("receipt", 0);
                    await socket.CloseOutputAsync(status, null, timeout.Token);
                }
                else await socket.SendAsync(" "u8.ToArray().AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
            }
            var close = await socket.ReceiveAsync(new ArraySegment<byte>(new byte[1]), timeout.Token);
            Assert.Equal(status, close.CloseStatus);
        }
        Assert.Equal(1, codec.Calls);
    }

    internal sealed class ManualClock : TimeProvider, ITimer
    {
        private TimerCallback? _callback;
        public long Milliseconds;
        internal bool Fail;
        internal bool Stopped;
        internal TimeSpan Due;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Fail ? throw new IOException("clock") : Milliseconds;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            return this;
        }

        public void Wake() => _callback!(null);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Due = dueTime;
            return true;
        }

        public void Dispose() => Stopped = true;
        public ValueTask DisposeAsync() { Dispose(); return default; }
    }

    internal static GameMessage Take(IGameSubscription sub, GameMessageType type, long step)
    {
        Assert.True(sub.Messages.TryRead(out var message));
        Assert.Equal(type, message.Type);
        Assert.Equal(step, message.Step);
        return message;
    }

    [Fact]
    public async Task OnlyAnAgentStartsTheWindowAndStaleTimersCannotReplayATick()
    {
        var clock = new ManualClock();
        var channel = new GameChannelOptions(TimeSpan.FromSeconds(3), clock: clock);
        Assert.Equal(64, channel.Capacity);
        Assert.Throws<ArgumentOutOfRangeException>(() => new GameChannelOptions(TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GameChannelOptions(TimeSpan.MaxValue));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GameChannelOptions(capacity: 1));
        await using var host = await ServerHost.StartAsync(channel: channel);
        var duel = new Duel(host);
        using var observer = duel.Exchange.Subscribe(duel.A, duel.Game, GameRole.Observer);
        Take(observer, GameMessageType.State, 0);
        Assert.Equal(TimeSpan.Zero, clock.Due);
        observer.Submit(new(duel.Game, 0, "Skip"));
        Assert.Equal("forbidden", Take(observer, GameMessageType.Error, 0).Code);
        Assert.Equal(1, host.Advance(duel.Game).Number);
        Take(observer, GameMessageType.State, 1);

        using var first = duel.Exchange.Subscribe(duel.A, duel.Game, GameRole.Agent);
        Assert.Throws<InvalidOperationException>(() => host.Advance(duel.Game));
        Take(first, GameMessageType.State, 1);
        Assert.Equal(3000, Take(first, GameMessageType.Request, 1).RemainingMs);
        first.Submit(new(duel.Game, 1, "Skip"));
        var accepted = Take(first, GameMessageType.Receipt, 1);
        first.Dispose();
        clock.Milliseconds = 1200;
        clock.Wake();
        Assert.Equal(TimeSpan.FromMilliseconds(1800), clock.Due);
        Assert.False(observer.Messages.TryRead(out _));
        var another = duel.Api.Login("pilot", "test-pass");
        using var resumed = duel.Exchange.Subscribe(another, duel.Game, GameRole.Agent);
        Take(resumed, GameMessageType.State, 1);
        var request = Take(resumed, GameMessageType.Request, 1);
        Assert.Equal(1800, request.RemainingMs);
        Assert.Same(accepted.Receipt, request.Receipt);
        resumed.Submit(new(duel.Game, 1, "Move", duel.Ship, new()));
        Assert.Equal("conflict", Take(resumed, GameMessageType.Error, 1).Code);
        clock.Milliseconds = 3000;
        clock.Wake();
        clock.Wake();
        Take(observer, GameMessageType.State, 2);
        Assert.False(observer.Messages.TryRead(out _));
        var result = Take(resumed, GameMessageType.State, 2);
        Assert.Equal(ReplyEffect.Skipped, Assert.Single(result.Outcomes!.Value).Effect);
        Assert.Null(Take(resumed, GameMessageType.Request, 2).Receipt);
        resumed.Dispose();
        clock.Milliseconds = 6000;
        clock.Wake();
        Take(observer, GameMessageType.State, 3);
        await host.StopAsync();
        clock.Wake();
        Assert.True(clock.Stopped);
        Assert.True(observer.Disconnected.IsCancellationRequested);
    }

    [Fact]
    public async Task ARealDeadlinePublishesSilenceToTheSocketWithoutAnIncomingMessage()
    {
        await using var host = await ServerHost.StartAsync(channel: new(TimeSpan.FromMilliseconds(150)));
        var duel = new Duel(host);
        using var client = new GameClient(duel.Game, duel.A.AccessToken);
        await client.Connect(host);
        await client.State(0, duel.Ship);
        await client.Read("request", 0);
        var frame = await client.State(1, duel.Ship);
        var outcome = Assert.Single(frame.GetProperty("outcomes").EnumerateArray());
        Assert.Equal("timedOut", outcome.GetProperty("effect").GetString());
        Assert.False(outcome.TryGetProperty("receipt", out _));
        await client.Read("request", 1);
    }

    [Fact]
    public async Task AFailureInTheDeadlineCallbackDisconnectsOnlyThatRouteWithoutPublishingAnUnfinishedTick()
    {
        var clock = new ManualClock();
        await using var host = await ServerHost.StartAsync(channel: new(clock: clock));
        var duel = new Duel(host);
        using var agent = duel.Exchange.Subscribe(duel.A, duel.Game, GameRole.Agent);
        Take(agent, GameMessageType.State, 0);
        Take(agent, GameMessageType.Request, 0);
        clock.Fail = true;
        clock.Wake();
        Assert.True(clock.Stopped);
        Assert.True(agent.Disconnected.IsCancellationRequested);
        Assert.False(agent.Messages.TryRead(out _));
        clock.Fail = false;
        using var observer = duel.Exchange.Subscribe(duel.B, duel.Game, GameRole.Observer);
        Take(observer, GameMessageType.State, 0);
        await host.StopAsync();
        Assert.True(observer.Disconnected.IsCancellationRequested);
    }

    [Fact]
    public async Task FullQueueDetachesOnlyItsReaderAndPreservesAnAcceptedMove()
    {
        await using var host = await ServerHost.StartAsync(channel: new(capacity: 2));
        var duel = new Duel(host);
        using var slow = duel.Exchange.Subscribe(duel.A, duel.Game, GameRole.Agent);
        using var observer = duel.Exchange.Subscribe(duel.B, duel.Game, GameRole.Observer);
        Take(observer, GameMessageType.State, 0);
        slow.Submit(new(duel.Game, 0, "Move", duel.Ship, new()));
        Assert.True(slow.Disconnected.IsCancellationRequested);
        Assert.Throws<ObjectDisposedException>(() => slow.Submit(new(duel.Game, 0, "Skip")));
        using var resumed = duel.Exchange.Subscribe(duel.A, duel.Game, GameRole.Agent, lastSeen: 0);
        var saved = Take(resumed, GameMessageType.State, 0).Receipt;
        Assert.Equal(ReplyStatus.Accepted, saved!.Status);
        Assert.Same(saved, Take(resumed, GameMessageType.Request, 0).Receipt);
        using var b = duel.Exchange.Subscribe(duel.B, duel.Game, GameRole.Agent);
        b.Submit(new(duel.Game, 0, "Skip"));
        Assert.True(b.Disconnected.IsCancellationRequested);
        var result = Take(observer, GameMessageType.State, 1);
        Assert.Equal(1, result.Battle!.Objects[duel.Ship].Position[0]);
        Assert.Same(result.Battle, Take(resumed, GameMessageType.State, 1).Battle);
        Take(resumed, GameMessageType.Request, 1);
        Assert.False(resumed.Disconnected.IsCancellationRequested);
        Assert.False(observer.Disconnected.IsCancellationRequested);
    }

    [Fact]
    public async Task StoppingTheHostTerminatesAnActiveSubscriptionAndItsPendingRead()
    {
        await using var host = await ServerHost.StartAsync();
        var duel = new Duel(host);
        using var client = new GameClient(duel.Game, duel.A.AccessToken);
        await client.Connect(host);
        await client.State(0, duel.Ship);
        await client.Read("request", 0);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = client.Socket.ReceiveAsync(new ArraySegment<byte>(new byte[1]), timeout.Token);
        await host.StopAsync().WaitAsync(timeout.Token);
        await Assert.ThrowsAsync<WebSocketException>(() => pending);
        Assert.Throws<ObjectDisposedException>(() => duel.Exchange.Subscribe(duel.A, duel.Game, GameRole.Agent));
    }
}
