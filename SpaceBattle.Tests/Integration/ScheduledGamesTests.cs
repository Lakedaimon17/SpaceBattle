using System.Collections.Concurrent;
using SpaceBattle.Lib;
using SpaceBattle.Server;
using Xunit.Abstractions;
using static SpaceBattle.Server.GameMessageType;
using static SpaceBattle.Tests.GameChannelTests;

namespace SpaceBattle.Tests;

public sealed class ScheduledGamesTests(ITestOutputHelper output)
{
    private sealed class Event(Action execute) : ICommand
    {
        public void Execute() => execute();
    }

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task AutonomousEventsWakeOneOwnerWithoutAnAgent()
    {
        await using var host = await ServerHost.StartAsync(() => Scheduling.RegisterRoundRobin());
        var duel = new Duel(host);
        var caller = Thread.CurrentThread;
        var threads = new List<Thread>();
        var ticks = new List<long>();
        var signal = new Event(() =>
        {
            threads.Add(Thread.CurrentThread);
            ticks.Add(Ioc.Resolve<long>("Battle.Time"));
        });
        host.Signal(duel.Game, signal);
        using var watch = duel.Exchange.Subscribe(duel.A, duel.Game, GameRole.Observer);
        Take(watch, State, 1);
        host.Signal(duel.Game, signal);
        Take(watch, State, 2);
        Assert.Equal(3, host.Advance(duel.Game).Number);
        Take(watch, State, 3);
        Assert.Equal([1L, 2L], ticks);
        var owner = Assert.Single(threads.Distinct());
        Assert.NotSame(caller, owner);
        output.WriteLine($"owner={owner.ManagedThreadId}");
        await host.StopAsync().WaitAsync(Limit);
        Assert.False(owner.IsAlive);
    }

    private static IGameSubscription Join(Duel duel, PlayerSession player, long n = 0)
    {
        var client = duel.Exchange.Subscribe(player, duel.Game, GameRole.Agent);
        Take(client, State, n);
        Take(client, Request, n);
        return client;
    }

    private static async Task<GameMessage> Read(IGameSubscription client, GameMessageType type, long n)
    {
        using var limit = new CancellationTokenSource(Limit);
        var message = await client.Messages.ReadAsync(limit.Token);
        Assert.Equal(type, message.Type);
        Assert.Equal(n, message.Step);
        return message;
    }

    // Pause just after the worker observed an empty queue, before it takes the wait lock.
    private sealed class IdleBarrier
    {
        internal readonly TaskCompletionSource Paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly ConcurrentQueue<SchedulerEvent> Turns = [];
        internal int Arm;

        internal void Trace(SchedulerEvent evt)
        {
            if (evt.Reason != DispatchReason.Idle) Turns.Enqueue(evt);
            else if (Interlocked.Exchange(ref Arm, 0) != 0)
            {
                Paused.TrySetResult();
                Resume.Task.Wait(Limit);
            }
        }
    }

    [Theory]
    [InlineData(99, "Move", ReplyEffect.Executed)]
    [InlineData(99, "Skip", ReplyEffect.Skipped)]
    [InlineData(100, "Move", ReplyEffect.TimedOut)]
    [InlineData(101, "Move", ReplyEffect.TimedOut)]
    [InlineData(100, null, ReplyEffect.TimedOut)]
    public async Task BusyWaitingGameCannotStarveItsNeighbor(int now, string? action, ReplyEffect effect)
    {
        var clock = new ManualClock();
        var trace = new IdleBarrier();
        await using var host = await ServerHost.StartAsync(() => Scheduling.RegisterRoundRobin(2, trace.Trace),
            new(TimeSpan.FromMilliseconds(100), capacity: 128, clock: clock, inputCapacity: 64));
        var a = new Duel(host, null, new RuleDescriptor("Meteorites", ("Count", "1")));
        var b = new Duel(host, a);
        host.Advance(a.Game);
        using var first = Join(b, b.A);
        using var second = Join(b, b.B);
        using var pilot = Join(a, a.A, 1);
        using var peer = Join(a, a.B, 1);
        using var viewer = a.Exchange.Subscribe(a.A, a.Game, GameRole.Observer);
        var initial = Take(viewer, State, 1).Battle!;
        var move = new GameReply(a.Game, 1, "Move", a.Ship, new());
        pilot.Submit(move);
        var accepted = (await Read(pilot, Receipt, 1)).Receipt;
        var events = new List<(long Tick, int X, int Thread)>();
        host.Signal(a.Game, new Event(() =>
        {
            var registry = Ioc.Resolve<Dictionary<Guid, IDictionary<string, object>>>("Game.Registry");
            events.Add((Ioc.Resolve<long>("Battle.Time"), ((Vector)registry[a.Ship]["Position"]).Coordinates[0],
                Environment.CurrentManagedThreadId));
        }));
        Assert.Throws<InvalidOperationException>(() => host.Advance(a.Game));

        clock.Milliseconds = 50;
        Interlocked.Exchange(ref trace.Arm, 1);
        clock.Wake();
        try
        {
            await trace.Paused.Task.WaitAsync(Limit);
            // No second wake after the barrier. A lost notification would hang the ready game.
            first.Submit(new(b.Game, 0, "Skip"));
            second.Submit(new(b.Game, 0, "Move", b.Target, new()));
            for (var i = 0; i < 48; i++) pilot.Submit(move);
        }
        finally { trace.Resume.TrySetResult(); }

        await Read(first, Receipt, 0);
        Assert.Equal(7, (await Read(first, State, 1)).Battle!.Objects[b.Target].Position[0]);
        for (var i = 0; i < 48; i++) Assert.Equal(accepted, (await Read(pilot, Receipt, 1)).Receipt);
        Assert.Empty(events);
        Assert.False(viewer.Messages.TryRead(out _));
        using var check = a.Exchange.Subscribe(a.B, a.Game, GameRole.Observer);
        Assert.Same(initial, Take(check, State, 1).Battle);
        var neighbor = Assert.Single(trace.Turns, t => t.GameId == b.Game && t.Reason == DispatchReason.Answers);
        Assert.True(neighbor.PendingInputs > 0);
        Assert.Equal(TimeSpan.FromMilliseconds(50), neighbor.AnswerWait);

        clock.Milliseconds = now;
        if (action is null)
        {
            peer.Dispose();
            clock.Wake();
        }
        else
        {
            peer.Submit(action == "Skip" ? new(a.Game, 1, action) : new(a.Game, 1, action, a.Target, new()));
            if (now < 100) await Read(peer, Receipt, 1);
            else Assert.Equal("closed", (await Read(peer, Error, 1)).Code);
        }
        var after = (await Read(viewer, State, 2)).Battle!;
        Assert.Equal((2L, 1, neighbor.ThreadId), Assert.Single(events));
        Assert.Equal(0, initial.Objects[a.Ship].Position[0]);
        Assert.Equal(effect == ReplyEffect.Executed ? 7 : 8, after.Objects[a.Target].Position[0]);
        var meteor = Assert.Single(after.Objects, pair => pair.Value.Type == "Meteorite");
        Assert.Equal(-4, meteor.Value.Position[0]);
        clock.Milliseconds = 101;
        clock.Wake();
        clock.Wake();
        using var resumed = a.Exchange.Subscribe(a.B, a.Game, GameRole.Agent);
        var result = Assert.Single(Take(resumed, State, 2).Outcomes!.Value);
        Assert.Equal(effect, result.Effect);
        Assert.Equal(effect == ReplyEffect.TimedOut, result.Receipt is null);
        Assert.False(viewer.Messages.TryRead(out _));
        var expected = now < 100 ? DispatchReason.Answers : DispatchReason.Deadline;
        var firstTurn = Assert.Single(trace.Turns, t => t.GameId == a.Game && t.Reason == expected);
        Assert.Equal(TimeSpan.FromMilliseconds(Math.Min(100, now)), firstTurn.AnswerWait);
        Assert.All(trace.Turns, turn =>
        {
            Assert.True(turn.QueueWait >= TimeSpan.Zero);
            if (turn.Reason == DispatchReason.Continuation) Assert.Equal(TimeSpan.Zero, turn.AnswerWait);
        });
        Assert.Equal([(a.Game, DispatchReason.Local), (b.Game, DispatchReason.Answers), (a.Game, expected)],
            trace.Turns.Where(e => e.Reason != DispatchReason.Continuation).Select(e => (e.GameId, e.Reason)));
        Assert.Single(trace.Turns.Select(t => t.ThreadId).Distinct());
        foreach (var turn in trace.Turns) output.WriteLine($"{(turn.GameId == a.Game ? "A" : "B")} {turn}");
        clock.Milliseconds = 210;
        clock.Wake();
        Assert.Equal(-3, (await Read(viewer, State, 3)).Battle!.Objects[meteor.Key].Position[0]);
        Assert.Single(events);
    }

    [Fact]
    public async Task RealSocketAndTimerShareTheWorker()
    {
        var turns = new ConcurrentQueue<SchedulerEvent>();
        await using var host = await ServerHost.StartAsync(() => Scheduling.RegisterRoundRobin(observe: turns.Enqueue),
            new(TimeSpan.FromMilliseconds(800)));
        var duel = new Duel(host);
        using var agent = new GameClient(duel.Game, duel.A.AccessToken);
        await agent.Connect(host);
        await agent.State(0, duel.Ship);
        await agent.Read("request", 0);
        await agent.Order(0, "Move", duel.Ship);
        await agent.Read("receipt", 0);
        var state = await agent.State(1, duel.Ship);
        Assert.Equal("executed", state.GetProperty("outcomes")[0].GetProperty("effect").GetString());
        Assert.Contains(turns, evt => evt.GameId == duel.Game && evt.Reason == DispatchReason.Deadline);
    }

    [Fact]
    public async Task DuplicateReadinessAndLateTimerCannotScheduleTwoTicks()
    {
        var clock = new ManualClock();
        var trace = new IdleBarrier();
        await using var host = await ServerHost.StartAsync(() => Scheduling.RegisterRoundRobin(8, trace.Trace),
            new(clock: clock));
        var duel = new Duel(host);
        using var a = Join(duel, duel.A);
        using var b = Join(duel, duel.B);
        Interlocked.Exchange(ref trace.Arm, 1);
        clock.Wake();
        try
        {
            await trace.Paused.Task.WaitAsync(Limit);
            a.Submit(new(duel.Game, 0, "Skip"));
            b.Submit(new(duel.Game, 0, "Skip"));
            b.Submit(new(duel.Game, 0, "Skip"));
            clock.Wake();
        }
        finally { trace.Resume.TrySetResult(); }
        var receipt = await Read(b, Receipt, 0);
        Assert.Equal(receipt, await Read(b, Receipt, 0));
        await Read(b, State, 1);
        await Read(b, Request, 1);
        Assert.Equal(DispatchReason.Answers, Assert.Single(trace.Turns).Reason);
        Assert.Equal(2, host.Traffic.Accepted);
        await host.StopAsync().WaitAsync(Limit);
        clock.Wake();
        Assert.True(clock.Stopped);
        Assert.Throws<ObjectDisposedException>(() => a.Submit(new(duel.Game, 1, "Skip")));
        Assert.Throws<ObjectDisposedException>(() => host.Advance(duel.Game));
    }

    // Each dedicated producer blocks only on its synchronous host call while the worker is paused.
    private static Task<T> QueueCall<T>(Func<T> call)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { result.SetResult(call()); }
            catch (Exception error) { result.SetException(error); }
        }) { IsBackground = true };
        thread.Start();
        Assert.True(SpinWait.SpinUntil(() => thread.ThreadState.HasFlag(ThreadState.WaitSleepJoin), Limit));
        return result.Task;
    }

    [Fact]
    public async Task LongStepYieldsBetweenOrdersAndReconnectSeesOnlyCommittedFrames()
    {
        var continuous = await RunDuel(false);
        Assert.Equal(continuous, await RunDuel(true));
    }

    private static async Task<(int X, int? Fuel, int Queue, ReplyEffect First, ReplyEffect Second, long Hit)> RunDuel(bool sliced)
    {
        var clock = new ManualClock();
        var trace = new IdleBarrier();
        var neighbor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid other = default;
        await using var host = await ServerHost.StartAsync(() =>
        {
            if (sliced) Scheduling.RegisterRoundRobin(8, turn =>
            {
                trace.Trace(turn);
                if (turn.GameId == other && turn.Reason == DispatchReason.Answers)
                {
                    neighbor.TrySetResult();
                    resume.Task.Wait(Limit);
                }
            });
        }, new(clock: clock));
        var a = new Duel(host, null, new RuleDescriptor("FuelMovement", ("Cost", "2")));
        var b = new Duel(host, a);
        other = b.Game;
        host.Advance(a.Game, new LocalOrder(a.A.PlayerId, "Fire", a.Ship));
        for (var n = 2; n <= 4; n++) host.Advance(a.Game);
        using var pilot = Join(a, a.A, 4);
        using var peer = Join(a, a.B, 4);
        using var left = Join(b, b.A);
        using var right = Join(b, b.B);
        using var viewer = a.Exchange.Subscribe(a.B, a.Game, GameRole.Observer);
        var initial = Take(viewer, State, 4).Battle!;
        var shot = Assert.Single(initial.Objects, p => p.Value.Type == "Projectile").Key;
        var events = new List<(int X, int Fuel, int Queue)>();
        Queue<ICommand>? queue = null;
        host.Signal(a.Game, new Event(() =>
        {
            var ship = Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", a.Ship);
            queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
            events.Add((((Vector)ship["Position"]).Coordinates[0], (int)ship["Fuel"], queue.Count));
        }));
        var move = new GameReply(a.Game, 4, "Move", a.Ship, new());
        pilot.Submit(move);
        var receipt = (await Read(pilot, Receipt, 4)).Receipt;
        trace.Turns.Clear();
        if (sliced)
        {
            Interlocked.Exchange(ref trace.Arm, 1);
            clock.Wake();
            await trace.Paused.Task.WaitAsync(Limit);
        }
        try
        {
            peer.Submit(new(a.Game, 4, "Rotate", a.Target, new()));
            left.Submit(new(b.Game, 0, "Skip"));
            right.Submit(new(b.Game, 0, "Skip"));
        }
        finally { trace.Resume.TrySetResult(); }

        if (sliced)
        {
            Task<IGameSubscription> watch, agent, withoutCursor;
            try
            {
                await neighbor.Task.WaitAsync(Limit);
                Assert.Empty(events);
                Assert.False(viewer.Messages.TryRead(out _));
                watch = QueueCall(() => a.Exchange.Subscribe(a.B, a.Game, GameRole.Observer, 4));
                agent = QueueCall(() => a.Exchange.Subscribe(a.A, a.Game, GameRole.Agent, 4));
                withoutCursor = QueueCall(() => a.Exchange.Subscribe(a.A, a.Game, GameRole.Agent));
                pilot.Submit(move);
                clock.Wake();
            }
            finally { resume.TrySetResult(); }
            using var observer = await watch.WaitAsync(Limit);
            using var rejoined = await agent.WaitAsync(Limit);
            using var fresh = await withoutCursor.WaitAsync(Limit);
            Assert.Equal(receipt, Take(fresh, State, 4).Receipt);
            Assert.Same(initial, Take(observer, State, 4).Battle);
            var restored = Take(rejoined, State, 4);
            Assert.Same(initial, restored.Battle);
            Assert.Equal(receipt, restored.Receipt);
            Assert.Equal(4, Assert.Single(restored.Ships!.Value).Fuel);
            Assert.Equal(receipt, (await Read(pilot, Receipt, 4)).Receipt);
            Assert.Same((await Read(observer, State, 5)).Battle, (await Read(rejoined, State, 5)).Battle);
            await Read(fresh, State, 5);
            Assert.Equal([a.Game, b.Game, a.Game, a.Game, a.Game, a.Game], trace.Turns.Select(t => t.GameId));
            Assert.Equal([DispatchReason.Answers, DispatchReason.Answers, .. Enumerable.Repeat(DispatchReason.Continuation, 4)],
                trace.Turns.Select(t => t.Reason));
        }
        await Read(left, Receipt, 0);
        await Read(left, State, 1);
        var final = (await Read(viewer, State, 5)).Battle!;
        var first = await Read(pilot, State, 5);
        await Read(peer, Receipt, 4);
        var second = await Read(peer, State, 5);
        Assert.Equal((1, 2, 1), Assert.Single(events));
        Assert.Empty(queue!);
        Assert.Equal(BattleOutcome.Victory(a.A.PlayerId), final.Outcome);
        Assert.Equal(new HitEvent(a.Game, 5, 0, shot, a.Target), Assert.Single(final.Hits));
        Assert.Same(final, first.Battle);
        Assert.False(viewer.Messages.TryRead(out _));
        Assert.Equal(4, host.Traffic.Accepted);
        var outcome = Assert.Single(first.Outcomes!.Value);
        Assert.Equal(receipt, outcome.Receipt);
        Assert.Equal(ReplyEffect.Executed, outcome.Effect);
        Assert.Equal(ReplyEffect.Executed, Assert.Single(second.Outcomes!.Value).Effect);
        return (final.Objects[a.Ship].Position[0], Assert.Single(first.Ships!.Value).Fuel, queue!.Count,
            outcome.Effect, Assert.Single(second.Outcomes!.Value).Effect, final.Hits[0].Tick);
    }

    [Fact]
    public void InvalidQuantumCannotLeaveAReadyGameSpinning()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Scheduling.RegisterQuantum(0, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => Scheduling.RegisterQuantum(1, TimeSpan.FromTicks(-1)));
    }

    [Theory]
    [InlineData(9, "A1 A2 B A3")]
    [InlineData(10, "A1 B A2 A3")]
    [InlineData(11, "A1 B A2 A3")]
    [InlineData(0, "A1 B A2 A3", true)]
    public async Task OneVisitStopsAtTheFirstOfTimeOrCommandLimit(int elapsed, string expected, bool failClock = false)
    {
        var clock = new ManualClock();
        var trace = new IdleBarrier();
        await using var host = await ServerHost.StartAsync(() =>
        {
            Scheduling.RegisterRoundRobin(8, trace.Trace);
            Scheduling.RegisterQuantum(2, TimeSpan.FromMilliseconds(10), clock);
        });
        var a = new Duel(host);
        var b = new Duel(host, a);
        var effects = new List<string>();
        Task<bool> Send(Duel duel, string label, int cost = 0) => QueueCall(() =>
        {
            host.Signal(duel.Game, new Event(() =>
            {
                effects.Add(label);
                clock.Milliseconds += cost;
                if (failClock) clock.Fail = label == "A1";
            }));
            return true;
        });

        using var watch = b.Exchange.Subscribe(b.A, b.Game, GameRole.Observer);
        Take(watch, State, 0);
        Interlocked.Exchange(ref trace.Arm, 1);
        watch.Submit(new(b.Game, 0, "Skip"));
        await trace.Paused.Task.WaitAsync(Limit);
        Task[] pending;
        try { pending = [Send(a, "A1", elapsed), Send(a, "A2"), Send(a, "A3"), Send(b, "B")]; }
        finally { trace.Resume.TrySetResult(); }
        await Task.WhenAll(pending).WaitAsync(Limit);
        Assert.Equal(expected, string.Join(" ", effects));
        Assert.Equal([a.Game, b.Game, a.Game], trace.Turns.Select(t => t.GameId));
        output.WriteLine($"Q=2 budget=10ms A1={elapsed}ms fail={failClock} effects={string.Join(" ", effects)}");
    }

    [Fact]
    public async Task PendingLocalTurnsRotateAndAnAgentJoiningBeforeDispatchKeepsItsFrame()
    {
        var trace = new IdleBarrier();
        await using var host = await ServerHost.StartAsync(() => Scheduling.RegisterRoundRobin(8, trace.Trace));
        var a = new Duel(host);
        var b = new Duel(host, a);
        var c = new Duel(host, a);
        var events = 0;
        using var watch = b.Exchange.Subscribe(b.A, b.Game, GameRole.Observer);
        Take(watch, State, 0);
        Interlocked.Exchange(ref trace.Arm, 1);
        watch.Submit(new(b.Game, 0, "Skip"));
        await trace.Paused.Task.WaitAsync(Limit);
        Task<TickResult> first, second, other;
        Task<bool> signal;
        Task<IGameSubscription> join;
        try
        {
            first = QueueCall(() => host.Advance(a.Game));
            second = QueueCall(() => host.Advance(a.Game));
            other = QueueCall(() => host.Advance(b.Game));
            signal = QueueCall(() =>
            {
                host.Signal(c.Game, new Event(() => events++));
                return true;
            });
            join = QueueCall(() => c.Exchange.Subscribe(c.A, c.Game, GameRole.Agent));
        }
        finally { trace.Resume.TrySetResult(); }
        Assert.Equal(1, (await first.WaitAsync(Limit)).Number);
        Assert.Equal(1, (await other.WaitAsync(Limit)).Number);
        Assert.Equal(2, (await second.WaitAsync(Limit)).Number);
        Assert.True(await signal.WaitAsync(Limit));
        Assert.Equal([a.Game, b.Game, c.Game, a.Game], trace.Turns.Select(t => t.GameId));
        using var agent = await join.WaitAsync(Limit);
        Take(agent, State, 0);
        Take(agent, Request, 0);
        Assert.Equal(0, events);
        using var peer = Join(c, c.B);
        agent.Submit(new(c.Game, 0, "Skip"));
        peer.Submit(new(c.Game, 0, "Skip"));
        await Read(peer, Receipt, 0);
        await Read(peer, State, 1);
        Assert.Equal(1, events);
    }

    [Fact]
    public async Task AThrowingEventClosesOnlyTheBrokenRouteAndTheObserverCannotStopTheLoop()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Scheduling.RegisterRoundRobin(0));
        var failedTrace = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await ServerHost.StartAsync(() => Scheduling.RegisterRoundRobin(observe: evt =>
        {
            if (evt.Reason == DispatchReason.Answers)
            {
                failedTrace.TrySetResult();
                throw new IOException("diagnostics offline");
            }
        }));
        var a = new Duel(host);
        var b = new Duel(host, a);
        using var first = Join(a, a.A);
        using var second = Join(a, a.B);
        using var watch = a.Exchange.Subscribe(a.A, a.Game, GameRole.Observer);
        Take(watch, State, 0);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var onDisconnect = watch.Disconnected.Register(() => disconnected.TrySetResult());
        host.Signal(a.Game, new Event(() => throw new IOException("event failure")));
        first.Submit(new(a.Game, 0, "Skip"));
        second.Submit(new(a.Game, 0, "Skip"));
        await failedTrace.Task.WaitAsync(Limit);
        await watch.Messages.Completion.WaitAsync(Limit);
        await disconnected.Task.WaitAsync(Limit);
        Assert.True(watch.Disconnected.IsCancellationRequested);
        Assert.False(watch.Messages.TryRead(out _));
        Exception? nested = null;
        Exception? selfStop = null;
        host.Signal(b.Game, new Event(() =>
        {
            nested = Record.Exception(() => host.Advance(b.Game));
            selfStop = Record.Exception(() => { _ = host.StopAsync(); });
        }));
        Assert.IsType<InvalidOperationException>(nested);
        Assert.IsType<InvalidOperationException>(selfStop);
        Assert.Equal(2, host.Advance(b.Game).Number);
    }

    [Fact]
    public async Task DisconnectedQueuedInputIsReleasedBeforeTheNextAttempt()
    {
        var trace = new IdleBarrier();
        var clock = new ManualClock();
        await using var host = await ServerHost.StartAsync(() => Scheduling.RegisterRoundRobin(1, trace.Trace),
            new(clock: clock, inputCapacity: 1));
        var game = new Duel(host);
        using var a = Join(game, game.A);
        using var b = Join(game, game.B);
        Interlocked.Exchange(ref trace.Arm, 1);
        clock.Wake();
        try
        {
            await trace.Paused.Task.WaitAsync(Limit);
            a.Submit(new(game.Game, 0, "Skip"));
            a.Dispose();
            b.Submit(new(game.Game, 0, "Skip"));
            Assert.Equal("busy", Take(b, Error, 0).Code);
        }
        finally { trace.Resume.TrySetResult(); }
        using var rejoined = Join(game, game.A);
        Assert.Equal(0, host.Traffic.Accepted);
        b.Submit(new(game.Game, 0, "Skip"));
        await Read(b, Receipt, 0);
        Assert.Equal(1, host.Traffic.Accepted);
        Assert.Equal(1, host.Traffic.Busy);
        Assert.Empty(trace.Turns);
    }

    [Fact]
    public async Task ContinuousRetriesDuringThreeWebSocketStepsLeaveTheWaitingGameAtZero()
    {
        var clock = new ManualClock();
        var trace = new IdleBarrier();
        await using var host = await ServerHost.StartAsync(() => Scheduling.RegisterRoundRobin(4, trace.Trace),
            new(clock: clock, inputCapacity: 32));
        var a = new Duel(host);
        var b = new Duel(host, a);
        using var pilot = Join(a, a.A);
        using var watch = a.Exchange.Subscribe(a.A, a.Game, GameRole.Observer);
        Take(watch, State, 0);
        using var left = new GameClient(b.Game, b.A.AccessToken);
        using var right = new GameClient(b.Game, b.B.AccessToken);
        await Task.WhenAll(left.Connect(host), right.Connect(host));
        var move = new GameReply(a.Game, 0, "Move", a.Ship, new());
        pilot.Submit(move);
        var receipt = await Read(pilot, Receipt, 0);
        using var stop = new CancellationTokenSource(Limit);
        var repeated = 0;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = Task.Run(async () =>
        {
            for (var i = 0; i < 16; i++) pilot.Submit(move);
            while (!stop.IsCancellationRequested)
            {
                Assert.Equal(receipt, await Read(pilot, Receipt, 0));
                pilot.Submit(move);
                if (Interlocked.Increment(ref repeated) == 16) started.SetResult();
            }
        });
        try
        {
            await started.Task.WaitAsync(Limit);
            for (var n = 0; n < 3; n++)
            {
                var before = Volatile.Read(ref repeated);
                await left.State(n, b.Ship);
                await right.State(n, b.Target);
                await left.Read("request", n);
                await right.Read("request", n);
                await Task.WhenAll(left.Skip(n), right.Skip(n));
                await left.Read("receipt", n);
                await right.Read("receipt", n);
                Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref repeated) > before, Limit));
            }
            await left.State(3, b.Ship);
            await right.State(3, b.Target);
        }
        finally
        {
            stop.Cancel();
            await stream.WaitAsync(Limit);
        }
        Assert.Equal(7, host.Traffic.Accepted);
        Assert.Equal(0, host.Traffic.Busy);
        Assert.False(watch.Messages.TryRead(out _));
        Assert.Equal([b.Game, b.Game, b.Game], trace.Turns.Select(t => t.GameId));
        output.WriteLine($"A retries with receipts={repeated}, B published=3, A published=0");
    }
}
