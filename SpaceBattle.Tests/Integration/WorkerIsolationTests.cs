using System.Collections.Concurrent;
using SpaceBattle.Lib;
using SpaceBattle.Server;
using static SpaceBattle.Server.GameMessageType;
using static SpaceBattle.Tests.GameChannelTests;

namespace SpaceBattle.Tests;

public sealed class WorkerIsolationTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(8);

    private sealed class Event(Action action) : ICommand
    {
        public void Execute() => action();
    }

    private static IGameSubscription Join(Duel game, PlayerSession player, long number = 0)
    {
        var client = game.Exchange.Subscribe(player, game.Game, GameRole.Agent);
        Take(client, State, number);
        Take(client, Request, number);
        return client;
    }

    private static async Task<GameMessage> Read(IGameSubscription client, GameMessageType type, long number)
    {
        using var limit = new CancellationTokenSource(Limit);
        var message = await client.Messages.ReadAsync(limit.Token);
        Assert.Equal(type, message.Type);
        Assert.Equal(number, message.Step);
        return message;
    }

    [Fact]
    public async Task HeldCommandDoesNotBlockAnotherBattleOrParticipation()
    {
        var turns = new ConcurrentQueue<SchedulerEvent>();
        await using var host = await ServerHost.StartAsync(() => Scheduling.RegisterWorkers(2, observe: turns.Enqueue));
        var a = new Duel(host);
        var b = new Duel(host, a, new RuleDescriptor("FuelMovement", ("Cost", "2")));
        Assert.Equal(a.Ship, b.Ship);
        using var pilot = Join(b, b.A);
        using var peer = Join(b, b.B);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = Task.Run(() => host.Signal(a.Game, new Event(() =>
        {
            held.SetResult();
            if (!release.Task.Wait(Limit * 2)) throw new TimeoutException();
        })));
        try
        {
            await held.Task.WaitAsync(Limit);
            pilot.Submit(new(b.Game, 0, "Move", b.Ship, new()));
            peer.Submit(new(b.Game, 0, "Skip"));
            await Read(pilot, Receipt, 0);
            var next = await Read(pilot, State, 1);
            Assert.Equal(1, next.Battle!.Objects[b.Ship].Position[0]);
            Assert.Equal(2, Assert.Single(next.Ships!.Value).Fuel);
            Assert.Empty(await Task.Run(() => a.Api.For(a.A).GetHistory()).WaitAsync(Limit));
            Assert.False(blocked.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await blocked.WaitAsync(Limit);
        using var original = Join(a, a.A, 1);
        using var other = Join(a, a.B, 1);
        original.Submit(new(a.Game, 1, "Move", a.Ship, new()));
        other.Submit(new(a.Game, 1, "Skip"));
        await Read(original, Receipt, 1);
        Assert.Equal(4, Assert.Single((await Read(original, State, 2)).Ships!.Value).Fuel);
        int Owner(Guid id) => Assert.Single(turns.Where(t => t.GameId == id).Select(t => t.ThreadId).Distinct());
        Assert.NotEqual(Owner(a.Game), Owner(b.Game));
    }

    [Fact]
    public async Task CollidingIdsReachDifferentOwnersAndBothFinalsCountExactlyOnce()
    {
        Guid[] ids = [new("00000001-0000-0000-0000-000000000000"), new("00000000-0001-0000-0000-000000000000")];
        Assert.NotEqual(ids[0], ids[1]);
        Assert.Equal(ids[0].GetHashCode(), ids[1].GetHashCode());
        var next = new Queue<Guid>(ids);
        var turns = new ConcurrentQueue<SchedulerEvent>();
        await using var host = await ServerHost.StartAsync(() =>
        {
            Scheduling.RegisterWorkers(2, observe: turns.Enqueue);
            Scheduling.RegisterGameIds(next.Dequeue);
        });
        var a = new Duel(host);
        var b = new Duel(host, a);
        Assert.Equal(ids, new[] { a.Game, b.Game });
        Assert.Equal(a.Ship, b.Ship);
        using var barrier = new Barrier(2);
        var arrivals = new ConcurrentQueue<Guid>();
        foreach (var duel in new[] { a, b })
        {
            host.Advance(duel.Game, new LocalOrder(duel.A.PlayerId, "Fire", duel.Ship));
            for (var n = 2; n <= 4; n++) host.Advance(duel.Game);
        }

        using var first = Join(a, a.A, 4);
        using var second = Join(a, a.B, 4);
        using var third = Join(b, b.A, 4);
        using var fourth = Join(b, b.B, 4);
        using var left = a.Exchange.Subscribe(a.A, a.Game, GameRole.Observer);
        using var right = b.Exchange.Subscribe(b.A, b.Game, GameRole.Observer);
        foreach (var (game, viewer) in new[] { (a, left), (b, right) })
        {
            Take(viewer, State, 4);
            host.Signal(game.Game, new Event(() =>
            {
                arrivals.Enqueue(game.Game);
                if (!barrier.SignalAndWait(Limit)) throw new TimeoutException();
            }));
        }
        first.Submit(new(a.Game, 4, "Skip"));
        second.Submit(new(a.Game, 4, "Skip"));
        third.Submit(new(b.Game, 4, "Skip"));
        fourth.Submit(new(b.Game, 4, "Skip"));
        foreach (var (game, viewer) in new[] { (a, left), (b, right) })
        {
            var final = (await Read(viewer, State, 5)).Battle!;
            Assert.Equal(game.Game, final.GameId);
            Assert.Equal(game.Game, Assert.Single(final.Hits).GameId);
            Assert.Equal(BattleOutcome.Victory(a.A.PlayerId), final.Outcome);
            using var rejoin = game.Exchange.Subscribe(game.A, game.Game, GameRole.Observer);
            Assert.Same(final, Take(rejoin, State, 5).Battle);
            Assert.False(viewer.Messages.TryRead(out _));
        }
        Assert.Equal(ids.Order(), arrivals.Order());
        Assert.Equal(2, ids.Select(id => Assert.Single(turns.Where(t => t.GameId == id)
            .Select(t => t.ThreadId).Distinct())).Distinct().Count());
        await Read(first, Receipt, 4);
        await Read(first, State, 5);
        first.Submit(new(a.Game, 4, "Skip"));
        await Read(first, Receipt, 4);
        var winner = a.Api.For(a.A);
        var loser = a.Api.For(a.B);
        Assert.Equal(ids.Order(), winner.GetHistory().Select(r => r.GameId).Order());
        Assert.Equal(ids.Order(), loser.GetHistory().Select(r => r.GameId).Order());
        Assert.Equal(new PlayerStatistics(2, 0, 0), winner.GetStatistics());
        Assert.Equal(new PlayerStatistics(0, 2, 0), loser.GetStatistics());
        Assert.Equal([new RatingEntry(a.A.PlayerId, 1040), new RatingEntry(a.B.PlayerId, 960)], winner.GetRatingTable());
        Assert.Equal(4, host.Traffic.Accepted);
    }

    [Fact]
    public async Task FailureRestoresWorkerScopeAndCrossWorkerWaitIsRefused()
    {
        var roots = new ConcurrentDictionary<int, object>();
        var observations = new ConcurrentQueue<(Guid Game, object Scope)>();
        static object Current() => Ioc.Resolve<object>("IoC.Scope.Current");
        await using var host = await ServerHost.StartAsync(() => Scheduling.RegisterWorkers(2,
            observe: evt =>
            {
                if (evt.Reason != DispatchReason.Idle) observations.Enqueue((evt.GameId, Current()));
            },
            initializeWorker: _ => roots[Environment.CurrentManagedThreadId] = Current()));
        var a = new Duel(host);
        var b = new Duel(host, a);
        var c = new Duel(host, a);
        object? brokenScope = null;
        Exception? nested = null;
        int thread = 0;
        var error = Assert.Throws<IOException>(() => host.Signal(a.Game, new Event(() =>
        {
            thread = Environment.CurrentManagedThreadId;
            brokenScope = Current();
            nested = Record.Exception(() => host.Advance(b.Game));
            throw new IOException("broken A");
        })));
        Assert.Equal("broken A", error.Message);
        Assert.IsType<InvalidOperationException>(nested);
        Assert.Equal(1, host.Advance(b.Game).Number);
        host.Signal(c.Game, new Event(() =>
        {
            Assert.Equal(thread, Environment.CurrentManagedThreadId);
            Assert.NotSame(brokenScope, Current());
            Assert.NotSame(roots[thread], Current());
        }));
        Assert.NotSame(roots[thread], brokenScope);
        Assert.Same(roots[thread], Assert.Single(observations, item => item.Game == c.Game).Scope);
        Assert.Equal(2, host.Advance(c.Game).Number);
    }

    [Fact]
    public async Task ConcurrentSendersUseOneWriterPerBattleDuringNewAssignments()
    {
        await using var host = await ServerHost.StartAsync(() => Scheduling.RegisterWorkers(2));
        var game = new Duel(host);
        var threads = new ConcurrentQueue<int>();
        var numbers = new ConcurrentQueue<long>();
        var writing = 0;
        var commands = Enumerable.Range(0, 24).Select(_ => Task.Run(() =>
            host.Signal(game.Game, new Event(() =>
            {
                Assert.Equal(1, Interlocked.Increment(ref writing));
                threads.Enqueue(Environment.CurrentManagedThreadId);
                numbers.Enqueue(Ioc.Resolve<long>("Battle.Time"));
                Interlocked.Decrement(ref writing);
            })))).ToArray();
        var neighbor = new Duel(host, game);
        Assert.Equal(1, host.Advance(neighbor.Game).Number);
        await Task.WhenAll(commands).WaitAsync(Limit);
        Assert.Single(threads.Distinct());
        Assert.Equal(Enumerable.Range(1, 24).Select(n => (long)n), numbers);
    }

    [Fact]
    public async Task FailureOnSecondWorkerUnwindsBothThreadsBeforeStartingEndpoints()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Scheduling.RegisterWorkers(0));
        Assert.Throws<ArgumentNullException>(() => Scheduling.RegisterGameIds(null!));
        var started = new ConcurrentQueue<Thread>();
        var clock = new ManualClock();
        var failure = new IOException("worker 1");
        var endpointCreated = false;
        var error = await Assert.ThrowsAsync<IOException>(() => ServerHost.StartAsync(() =>
        {
            Scheduling.RegisterWorkers(3, initializeWorker: index =>
            {
                started.Enqueue(Thread.CurrentThread);
                if (index == 1) throw failure;
            });
            Endpoints.RegisterGame(exchange =>
            {
                endpointCreated = true;
                return new WebSocketGameEndpoint(exchange);
            });
        }, new(clock: clock)).WaitAsync(Limit));
        Assert.Same(failure, error);
        Assert.False(endpointCreated);
        Assert.Equal(2, started.Count);
        Assert.All(started, thread => Assert.False(thread.IsAlive));
        Assert.Equal(default, clock.Due);
    }

    [Fact]
    public async Task StopClosesAdmissionBeforeWaitingForHeldOwner()
    {
        var threads = new ConcurrentQueue<Thread>();
        var clock = new ManualClock();
        await using var host = await ServerHost.StartAsync(() => Scheduling.RegisterWorkers(2,
            initializeWorker: _ => threads.Enqueue(Thread.CurrentThread)), new(clock: clock));
        var a = new Duel(host);
        var b = new Duel(host, a);
        using var pilot = Join(b, b.A);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var command = Task.Run(() => host.Signal(a.Game, new Event(() =>
        {
            held.SetResult();
            if (!release.Task.Wait(Limit * 2)) throw new TimeoutException();
        })));
        await held.Task.WaitAsync(Limit);
        var returned = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var caller = Task.Run(() => returned.SetResult(host.StopAsync()));
        try
        {
            var stop = await returned.Task.WaitAsync(Limit);
            Assert.False(stop.IsCompleted);
            Assert.Same(stop, host.StopAsync());
            clock.Wake();
            Assert.Throws<ObjectDisposedException>(() => pilot.Submit(new(b.Game, 0, "Skip")));
            Assert.Throws<ObjectDisposedException>(() => host.Advance(a.Game));
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(command, caller, host.StopAsync()).WaitAsync(Limit);
        Assert.All(threads, thread => Assert.False(thread.IsAlive));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task IdleOwnersAndOpenTimersStopTogether(int count)
    {
        var threads = new ConcurrentQueue<Thread>();
        var clock = new TimerLedger();
        await using var host = await ServerHost.StartAsync(() =>
        {
            if (count > 0) Scheduling.RegisterWorkers(count,
                initializeWorker: _ => threads.Enqueue(Thread.CurrentThread));
        }, new(clock: clock));
        var a = new Duel(host);
        var b = new Duel(host, a);
        using var first = Join(a, a.A);
        using var second = Join(b, b.B);
        Assert.Equal(2, clock.Timers.Count);
        var stop = host.StopAsync();
        Assert.Same(stop, host.StopAsync());
        await stop.WaitAsync(Limit);
        Assert.Equal(count, threads.Count);
        Assert.All(threads, thread => Assert.False(thread.IsAlive));
        Assert.All(clock.Timers, timer =>
        {
            Assert.True(timer.Stopped);
            timer.Wake();
        });
        Assert.Throws<ObjectDisposedException>(() => host.Advance(a.Game));
        Assert.Throws<ObjectDisposedException>(() => first.Submit(new(a.Game, 0, "Skip")));
    }

    private sealed class TimerLedger : TimeProvider
    {
        public ConcurrentQueue<ManualClock> Timers { get; } = new();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualClock();
            Timers.Enqueue(timer);
            return timer.CreateTimer(callback, state, dueTime, period);
        }
    }
}
