using SpaceBattle.Lib;
using SpaceBattle.Server;
using static SpaceBattle.Server.GameMessageType;
using static SpaceBattle.Tests.GameChannelTests;

namespace SpaceBattle.Tests;

public sealed class ReadinessTests
{
    private sealed class Event(Action run) : ICommand
    {
        public void Execute() => run();
    }

    private static IGameSubscription Join(Duel duel, PlayerSession player, long tick = 0)
    {
        var client = duel.Exchange.Subscribe(player, duel.Game, GameRole.Agent);
        Take(client, State, tick);
        Take(client, Request, tick);
        return client;
    }

    [Theory]
    [InlineData(99, "Move", ReplyEffect.Executed)]
    [InlineData(99, "Skip", ReplyEffect.Skipped)]
    [InlineData(100, "Move", ReplyEffect.TimedOut)]
    [InlineData(101, "Move", ReplyEffect.TimedOut)]
    [InlineData(100, null, ReplyEffect.TimedOut)]
    public async Task WaitingGameKeepsItsFrameWhileNeighborAdvancesAndEventRunsOnce(
        int now, string? action, ReplyEffect effect)
    {
        var clock = new ManualClock();
        await using var host = await ServerHost.StartAsync(channel: new(TimeSpan.FromMilliseconds(100), clock: clock));
        var a = new Duel(host, null, new RuleDescriptor("Meteorites", ("Count", "1")));
        var b = new Duel(host, a);
        host.Advance(a.Game);
        using var first = Join(b, b.A);
        using var second = Join(b, b.B);
        using var pilot = Join(a, a.A, 1);
        using var peer = Join(a, a.B, 1);
        using var viewer = a.Exchange.Subscribe(a.A, a.Game, GameRole.Observer);
        var initial = Take(viewer, State, 1).Battle!;
        pilot.Submit(new(a.Game, 1, "Move", a.Ship, new()));
        Take(pilot, Receipt, 1);
        var events = new List<(long Tick, int X)>();
        host.Signal(a.Game, new Event(() =>
        {
            var registry = Ioc.Resolve<Dictionary<Guid, IDictionary<string, object>>>("Game.Registry");
            events.Add((Ioc.Resolve<long>("Battle.Time"), ((Vector)registry[a.Ship]["Position"]).Coordinates[0]));
        }));
        clock.Milliseconds = 50;
        first.Submit(new(b.Game, 0, "Skip"));
        second.Submit(new(b.Game, 0, "Move", b.Target, new()));
        Take(first, Receipt, 0);
        Assert.Equal(7, Take(first, State, 1).Battle!.Objects[b.Target].Position[0]);
        Assert.Empty(events);
        Assert.False(viewer.Messages.TryRead(out _));
        using var check = a.Exchange.Subscribe(a.B, a.Game, GameRole.Observer);
        Assert.Same(initial, Take(check, State, 1).Battle);

        clock.Milliseconds = now;
        if (action is null)
        {
            peer.Dispose();
            clock.Wake();
        }
        else
        {
            peer.Submit(action == "Skip" ? new(a.Game, 1, action) : new(a.Game, 1, action, a.Target, new()));
            if (now < 100) Take(peer, Receipt, 1);
            else Assert.Equal("closed", Take(peer, Error, 1).Code);
        }
        var after = Take(viewer, State, 2).Battle!;
        Assert.Equal((2L, 1), Assert.Single(events));
        Assert.Equal(0, initial.Objects[a.Ship].Position[0]);
        Assert.Equal(effect == ReplyEffect.Executed ? 7 : 8, after.Objects[a.Target].Position[0]);
        var meteor = Assert.Single(after.Objects, pair => pair.Value.Type == "Meteorite");
        Assert.Equal(-4, meteor.Value.Position[0]);
        using var resumed = a.Exchange.Subscribe(a.B, a.Game, GameRole.Agent);
        var outcome = Assert.Single(Take(resumed, State, 2).Outcomes!.Value);
        Assert.Equal(effect, outcome.Effect);
        Assert.Equal(effect == ReplyEffect.TimedOut, outcome.Receipt is null);
        clock.Milliseconds = 101;
        clock.Wake();
        Assert.False(viewer.Messages.TryRead(out _));
        clock.Milliseconds = 210;
        clock.Wake();
        Assert.Equal(-3, Take(viewer, State, 3).Battle!.Objects[meteor.Key].Position[0]);
        Assert.Single(events);
    }

    [Fact]
    public async Task EventWakesAnUnopenedGameWithoutInputOrAgentAndSlowOutputCannotBlockIt()
    {
        await using var host = await ServerHost.StartAsync(channel: new(capacity: 2));
        var game = new Duel(host);
        var times = new List<long>();
        var signal = new Event(() => times.Add(Ioc.Resolve<long>("Battle.Time")));
        host.Signal(game.Game, signal);
        using var slow = game.Exchange.Subscribe(game.A, game.Game, GameRole.Observer);
        using var fast = game.Exchange.Subscribe(game.B, game.Game, GameRole.Observer);
        Take(fast, State, 1);
        host.Signal(game.Game, signal);
        Take(fast, State, 2);
        host.Signal(game.Game, signal);
        Take(fast, State, 3);
        Assert.Equal([1L, 2L, 3L], times);
        Assert.True(slow.Disconnected.IsCancellationRequested);
        Assert.False(fast.Disconnected.IsCancellationRequested);
        Assert.True(slow.Messages.CanCount);
        Assert.True(slow.Messages.CanPeek);
        Assert.Equal(2, slow.Messages.Count);
        Assert.True(slow.Messages.TryPeek(out var oldest));
        Assert.Same(oldest, Take(slow, State, 1));
        Take(slow, State, 2);
        await slow.Messages.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new ChannelTraffic(0, 0, 0, 0, 2) { PeakCommands = 1, OutputFull = 1 }, host.Traffic);
    }

    // Hold the first Receive at the deadline check without advancing the clock.
    internal sealed class PausedClock : TimeProvider
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Pause;

        public override long GetTimestamp()
        {
            if (Interlocked.Exchange(ref Pause, 0) == 1)
            {
                Entered.SetResult();
                Release.Task.Wait(TimeSpan.FromSeconds(15));
            }
            return 0;
        }
    }

    public enum Transport { Standard, LocalGame, LocalParticipation }

    [Theory]
    [InlineData(Transport.Standard)]
    [InlineData(Transport.LocalGame)]
    [InlineData(Transport.LocalParticipation)]
    public async Task FullInputReportsBusyBeforeRecordingAndAllowsADifferentRetry(Transport transport)
    {
        var clock = new PausedClock();
        Assert.Throws<ArgumentOutOfRangeException>(() => new GameChannelOptions(inputCapacity: 0));
        IGameExchange? exchange = null;
        IParticipationApi? api = null;
        await using var host = await ServerHost.StartAsync(() =>
        {
            if (transport == Transport.LocalGame)
                Endpoints.RegisterGame(game => new InMemoryGameEndpoint(exchange = game));
            if (transport == Transport.LocalParticipation)
                Endpoints.RegisterParticipation(players => new EndpointReplacementTests.TestParticipationEndpoint(api = players));
        }, new(clock: clock, inputCapacity: 1));
        var duel = new Duel(api ?? Assert.IsType<HttpParticipationEndpoint>(host.Participation).Api,
            exchange ?? Assert.IsType<WebSocketGameEndpoint>(host.Game).Exchange);
        using var pilot = duel.Exchange.Subscribe(duel.A, duel.Game, GameRole.Agent);
        Take(pilot, State, 0);
        Take(pilot, Request, 0);
        using IDuelClient peer = host.Game is InMemoryGameEndpoint local
            ? new EndpointReplacementTests.LocalClient(duel.Game, local.Subscribe(duel.B.AccessToken, duel.Game, GameRole.Agent))
            : new GameClient(duel.Game, duel.B.AccessToken);
        if (peer is GameClient socket) await socket.Connect(host);
        var initial = await peer.Read("state", 0);
        Assert.Equal(duel.Target, Assert.Single(initial.GetProperty("ships").EnumerateArray()).GetProperty("id").GetGuid());
        await peer.Read("request", 0);
        clock.Pause = 1;
        var held = Task.Factory.StartNew(() => pilot.Submit(new(duel.Game, 0, "Skip")),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await clock.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await peer.Order(0, "Move", duel.Target);
            var error = await peer.Read("error", 0).WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal("busy", error.GetProperty("code").GetString());
            Assert.Equal(5, error.EnumerateObject().Count());
            Assert.Equal(0, host.Traffic.Accepted);
        }
        finally { clock.Release.SetResult(); await held; }
        Take(pilot, Receipt, 0);
        Assert.False(pilot.Messages.TryRead(out _));
        await peer.Skip(0);
        await peer.Read("receipt", 0);
        var state = await peer.Read("state", 1);
        Assert.Equal(duel.Target, Assert.Single(state.GetProperty("ships").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal("skipped", state.GetProperty("outcomes")[0].GetProperty("effect").GetString());
        Assert.Equal(8, Take(pilot, State, 1).Battle!.Objects[duel.Target].Position[0]);
        Assert.Equal(2, host.Traffic.Accepted);
        Assert.Equal(1, host.Traffic.Busy);
        Assert.Equal(1, host.Traffic.PeakInput);
    }
}
