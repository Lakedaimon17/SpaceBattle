using System.Collections.Concurrent;
using SpaceBattle.Lib;
using SpaceBattle.Server;
using static SpaceBattle.Server.GameMessageType;
using static SpaceBattle.Tests.GameChannelTests;

namespace SpaceBattle.Tests;

public sealed class AdmissionTests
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
    public async Task FullCommandQueueProtectsAnAcceptedMoveAndRecoversAfterPublication()
    {
        await using var host = await ServerHost.StartAsync();
        var duel = new Duel(host);
        using var a = Join(duel, duel.A);
        using var b = Join(duel, duel.B);
        var move = new GameReply(duel.Game, 0, "Move", duel.Ship, new());
        a.Submit(move);
        var receipt = Take(a, Receipt, 0).Receipt;
        var events = 0;
        var signal = new Event(() => events++);
        for (var i = 0; i < 63; i++) host.Signal(duel.Game, signal);
        Assert.ThrowsAny<InvalidOperationException>(() => host.Signal(duel.Game, signal));
        b.Submit(new(duel.Game, 0, "Move", duel.Target, new()));
        Assert.Equal("busy", Take(b, Error, 0).Code);
        a.Submit(move);
        Assert.Equal(receipt, Take(a, Receipt, 0).Receipt);
        Assert.Equal(1, host.Traffic.Accepted);
        b.Submit(new(duel.Game, 0, "Skip"));
        Take(b, Receipt, 0);
        var next = Take(a, State, 1);
        Assert.Equal(1, next.Battle!.Objects[duel.Ship].Position[0]);
        Assert.Equal(8, next.Battle.Objects[duel.Target].Position[0]);
        Assert.Equal(receipt, Assert.Single(next.Outcomes!.Value).Receipt);
        Assert.Equal(63, events);
        host.Signal(duel.Game, signal);
        Take(b, State, 1);
        Take(b, Request, 1);
        b.Submit(new(duel.Game, 1, "Move", duel.Target, new()));
        Take(b, Receipt, 1);
        a.Submit(new(duel.Game, 1, "Skip"));
        Assert.Equal(7, Take(b, State, 2).Battle!.Objects[duel.Target].Position[0]);
        Assert.Equal(64, events);
    }

    [Theory]
    [InlineData(1, 4, 4)]
    [InlineData(4, 1, 4)]
    [InlineData(4, 4, 1)]
    public async Task EachIngressLimitRefusesBeforeAcceptanceAndReleasesItsSlot(int router, int worker, int game)
    {
        await using var host = await ServerHost.StartAsync(() => Scheduling.RegisterRoundRobin(),
            new(routerCapacity: router, workerCapacity: worker, inputCapacity: game));
        var held = new Duel(host);
        var duel = new Duel(host, held);
        using var a = Join(duel, duel.A);
        using var b = Join(duel, duel.B);
        var pause = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocked = Task.Run(() => host.Signal(held.Game, new Event(() =>
        {
            pause.SetResult();
            if (!resume.Task.Wait(Limit * 2)) throw new TimeoutException();
        })));
        var retry = new GameReply(duel.Game, 0, "Move", duel.Target, new());
        try
        {
            await pause.Task.WaitAsync(Limit);
            a.Submit(new(duel.Game, 0, "Skip"));
            b.Submit(retry);
            Assert.Equal("busy", Take(b, Error, 0).Code);
            var peak = host.Traffic;
            Assert.Equal(0, peak.Accepted);
            Assert.Equal(1, peak.Busy);
            Assert.Equal(router == 1 ? 1 : 0, peak.RouterBusy);
            Assert.Equal(worker == 1 ? 1 : 0, peak.WorkerBusy);
            Assert.Equal(game == 1 ? 1 : 0, peak.GameBusy);
            if (worker == 1)
            {
                Assert.Throws<GameBusyException>(() => host.Advance(held.Game));
                using var socket = new GameClient(duel.Game, duel.B.AccessToken);
                await Assert.ThrowsAsync<System.Net.WebSockets.WebSocketException>(() => socket.Connect(host));
            }
        }
        finally { resume.TrySetResult(); }
        await blocked.WaitAsync(Limit);
        await Read(a, Receipt, 0);
        // A subscription is a fence after the preceding delivery's finally block.
        using var watch = duel.Exchange.Subscribe(duel.A, duel.Game, GameRole.Observer);
        Take(watch, State, 0);
        b.Submit(retry);
        await Read(b, Receipt, 0);
        Assert.Equal(7, (await Read(watch, State, 1)).Battle!.Objects[duel.Target].Position[0]);
        var end = host.Traffic;
        Assert.Equal(3, end.Offered);
        Assert.Equal(2, end.Admitted);
        Assert.Equal(2, end.Delivered);
        Assert.Equal(2, end.Accepted);
        Assert.Equal(1, end.Executed);
        Assert.Equal(1, end.Skipped);
        Assert.Equal(2, end.PeakAnswers);
        Assert.InRange(end.PeakRouter, 1, router);
        Assert.InRange(end.PeakWorker, 1, worker);
        Assert.InRange(end.PeakInput, 1, game);
    }

    [Fact]
    public async Task OnlyOneReadySlotSurvivesWaitingRetriesAndContinuation()
    {
        var trace = new ConcurrentQueue<SchedulerEvent>();
        await using var host = await ServerHost.StartAsync(() => Scheduling.RegisterRoundRobin(observe: trace.Enqueue),
            new(readyCapacity: 1));
        var a = new Duel(host);
        var b = new Duel(host, a);
        var c = new Duel(host, a);
        using var pilot = Join(a, a.A);
        using var peer = Join(a, a.B);
        using var first = Join(b, b.A);
        using var second = Join(b, b.B);
        var move = new GameReply(a.Game, 0, "Move", a.Ship, new());
        var retry = new GameReply(b.Game, 0, "Rotate", b.Ship, new());
        pilot.Submit(move);
        var receipt = await Read(pilot, Receipt, 0);
        first.Submit(retry);
        Assert.Equal("busy", (await Read(first, Error, 0)).Code);
        Assert.Throws<GameBusyException>(() => host.Advance(c.Game));
        using var resumed = b.Exchange.Subscribe(b.A, b.Game, GameRole.Agent, 0);
        Assert.Null(Take(resumed, State, 0).Receipt);
        Assert.Null(Take(resumed, Request, 0).Receipt);
        Assert.DoesNotContain(trace, t => t.Reason != DispatchReason.Idle);
        pilot.Submit(move);
        Assert.Equal(receipt, await Read(pilot, Receipt, 0));
        peer.Submit(new(a.Game, 0, "Skip"));
        Assert.Equal(1, (await Read(pilot, State, 1)).Battle!.Objects[a.Ship].Position[0]);
        first.Submit(retry);
        await Read(first, Receipt, 0);
        second.Submit(new(b.Game, 0, "Skip"));
        await Read(first, State, 1);
        Assert.Equal(1, host.Advance(c.Game).Number);
        Assert.Equal([a.Game, a.Game, b.Game, b.Game, c.Game],
            trace.Where(t => t.Reason != DispatchReason.Idle).Select(t => t.GameId));
        Assert.Equal(1, host.Traffic.ReadyBusy);
        Assert.Equal(1, host.Traffic.PeakReady);
        Assert.Equal(1, host.Traffic.PeakReserved);
        Assert.Equal(1, host.Traffic.Repeated);
        Assert.Equal(4, host.Traffic.Accepted);
    }

    [Fact]
    public async Task AFullRepeatQueueCanStillBeStoppedWithoutLosingAReceipt()
    {
        await using var host = await ServerHost.StartAsync(channel: new(commandCapacity: 1));
        var duel = new Duel(host);
        using var a = Join(duel, duel.A);
        using var b = Join(duel, duel.B);
        void Play(long n, string action, OrderParameters parameters)
        {
            a.Submit(new(duel.Game, n, action, duel.Ship, parameters));
            var receipt = Take(a, Receipt, n);
            b.Submit(new(duel.Game, n, "Skip"));
            Take(b, Receipt, n);
            var result = Assert.Single(Take(a, State, n + 1).Outcomes!.Value);
            Assert.Equal(receipt.Receipt, result.Receipt);
            Assert.Equal(ReplyEffect.Executed, result.Effect);
            Take(a, Request, n + 1);
            Take(b, State, n + 1);
            Take(b, Request, n + 1);
        }
        Play(0, "Start", new("Move"));
        a.Submit(new(duel.Game, 1, "Fire", duel.Ship, new()));
        Assert.Equal("busy", Take(a, Error, 1).Code);
        Play(1, "Stop", new("Move"));
        Play(2, "Fire", new());
        Assert.Equal(1, host.Traffic.PeakCommands);
        Assert.Equal(1, host.Traffic.CommandBusy);
        Assert.Equal(6, host.Traffic.Accepted);
        Assert.Equal(3, host.Traffic.Executed);
        Assert.Equal(3, host.Traffic.Skipped);
    }

    [Fact]
    public async Task SilentDeadlineRetriesWithoutDisplacingAReservedStep()
    {
        var clock = new ManualClock();
        await using var host = await ServerHost.StartAsync(() => Scheduling.RegisterRoundRobin(),
            new(TimeSpan.FromMilliseconds(100), clock: clock, readyCapacity: 1));
        var a = new Duel(host);
        var b = new Duel(host, a);
        using var pilot = Join(a, a.A);
        using var quiet = Join(b, b.A);
        pilot.Submit(new(a.Game, 0, "Move", a.Ship, new()));
        await Read(pilot, Receipt, 0);
        clock.Milliseconds = 100;
        clock.Wake();
        Assert.True(SpinWait.SpinUntil(() => clock.Due == TimeSpan.FromMilliseconds(1), Limit));
        Assert.False(quiet.Messages.TryRead(out _));
        pilot.Submit(new(a.Game, 0, "Move", a.Ship, new()));
        await Read(pilot, Receipt, 0);
        await Read(pilot, State, 1);
        clock.Wake();
        await Read(quiet, State, 1);
        Assert.Equal(1, host.Traffic.PeakReady);
        Assert.Equal(1, host.Traffic.Accepted);
        Assert.Equal(1, host.Traffic.Executed);
        Assert.Equal(3, host.Traffic.TimedOut);
    }

    [Fact]
    public async Task WaitingAndRetryingOnOneWorkerDoesNotBlockTheOther()
    {
        var trace = new ConcurrentQueue<SchedulerEvent>();
        var clock = new ManualClock();
        await using var host = await ServerHost.StartAsync(() => Scheduling.RegisterWorkers(2, observe: trace.Enqueue),
            new(TimeSpan.FromMilliseconds(100), clock: clock, readyCapacity: 1, commandCapacity: 2));
        var a = new Duel(host);
        var b = new Duel(host, a);
        using var left = Join(b, b.A);
        using var right = Join(b, b.B);
        using var pilot = Join(a, a.A);
        using var watch = a.Exchange.Subscribe(a.B, a.Game, GameRole.Observer);
        Take(watch, State, 0);
        var reply = new GameReply(a.Game, 0, "Move", a.Ship, new());
        pilot.Submit(reply);
        var accepted = await Read(pilot, Receipt, 0);
        var events = 0;
        host.Signal(a.Game, new Event(() => events++));
        for (var n = 0; n < 3; n++)
        {
            pilot.Submit(reply);
            Assert.Equal(accepted, await Read(pilot, Receipt, 0));
            left.Submit(new(b.Game, n, "Skip"));
            right.Submit(new(b.Game, n, "Skip"));
            await Read(left, Receipt, n);
            await Read(left, State, n + 1);
            await Read(left, Request, n + 1);
        }
        Assert.Equal(0, events);
        Assert.False(watch.Messages.TryRead(out _));
        Assert.DoesNotContain(trace, t => t.GameId == a.Game);
        clock.Milliseconds = 100;
        clock.Wake();
        clock.Wake();
        var result = await Read(watch, State, 1);
        Assert.Equal(1, result.Battle!.Objects[a.Ship].Position[0]);
        Assert.Equal(1, events);
        Assert.Single(trace, t => t.GameId == a.Game && t.Reason == DispatchReason.Deadline);
        Assert.Equal(3, host.Traffic.Repeated);
        Assert.Equal(7, host.Traffic.Accepted);
        Assert.Equal(6, host.Traffic.Skipped);
        Assert.Equal(1, host.Traffic.TimedOut);
        Assert.Equal(0, host.Traffic.Busy);
    }

    [Fact]
    public async Task DeferredReceiptsCountOnlyWhenResolvedAndRejectedActionsReleaseCapacity()
    {
        await using var host = await ServerHost.StartAsync(channel: new(commandCapacity: 2));
        var game = new Duel(host, null, new RuleDescriptor("FuelMovement", ("Cost", "2")));
        var move = new LocalOrder(game.A.PlayerId, "Move", game.Ship);
        host.Advance(game.Game, move, move);
        using var a = Join(game, game.A, 1);
        using var b = Join(game, game.B, 1);
        a.Submit(new(game.Game, 1, "Move", game.Ship, new()));
        var receipt = Take(a, Receipt, 1).Receipt;
        b.Submit(new(game.Game, 1, "Skip"));
        Assert.Equal(ReplyEffect.Deferred, Assert.Single(Take(a, State, 2).Outcomes!.Value).Effect);
        Take(a, Request, 2);
        Assert.Equal(0, host.Traffic.Executed + host.Traffic.Rejected);
        a.Submit(new(game.Game, 2, "Rotate", game.Ship, new()));
        Take(a, Receipt, 2);
        b.Submit(new(game.Game, 2, "Skip"));
        var outcomes = Take(a, State, 3).Outcomes!.Value;
        Assert.Equal(receipt, outcomes[0].Receipt);
        Assert.Equal(OrderFailure.InsufficientFuel, outcomes[0].Reason);
        Assert.Equal(ReplyEffect.Executed, outcomes[1].Effect);
        var end = host.Traffic;
        Assert.Equal(1, end.Executed);
        Assert.Equal(1, end.Rejected);
        Assert.Equal(2, end.Skipped);
        Assert.Equal(end.Accepted, end.Executed + end.Rejected + end.Skipped);
        Assert.Equal(2, end.PeakCommands);
    }

    private static Task<T> QueueCall<T>(Func<T> operation)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { result.SetResult(operation()); }
            catch (Exception error) { result.SetException(error); }
        }) { IsBackground = true };
        thread.Start();
        Assert.True(SpinWait.SpinUntil(() => thread.ThreadState.HasFlag(ThreadState.WaitSleepJoin), Limit));
        return result.Task;
    }

    [Fact]
    public async Task EarlierTurnsDrainBeforeTheFirstAgentCanReserveTheGame()
    {
        var paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await ServerHost.StartAsync(() => Scheduling.RegisterRoundRobin(observe: evt =>
        {
            if (evt.Reason == DispatchReason.Local && paused.TrySetResult()) resume.Task.Wait(Limit);
        }), new(commandCapacity: 2));
        var held = new Duel(host);
        var game = new Duel(host, held);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var barrier = Task.Run(() => host.Signal(held.Game, new Event(() =>
        {
            entered.SetResult();
            if (!release.Task.Wait(Limit * 2)) throw new TimeoutException();
        })));
        await entered.Task.WaitAsync(Limit);
        Task<TickResult> first, second, full;
        Task<IGameSubscription> join;
        try
        {
            first = QueueCall(() => host.Advance(game.Game));
            second = QueueCall(() => host.Advance(game.Game));
            full = QueueCall(() => host.Advance(game.Game));
            join = QueueCall(() => Join(game, game.A));
        }
        finally { release.TrySetResult(); }
        await barrier.WaitAsync(Limit);
        using var pilot = await join.WaitAsync(Limit);
        var move = new GameReply(game.Game, 0, "Move", game.Ship, new());
        try
        {
            await paused.Task.WaitAsync(Limit);
            await Assert.ThrowsAsync<GameBusyException>(() => full.WaitAsync(Limit));
            pilot.Submit(move);
        }
        finally { resume.TrySetResult(); }
        Assert.Equal("busy", (await Read(pilot, Error, 0)).Code);
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.WaitAsync(Limit));
        await Assert.ThrowsAsync<InvalidOperationException>(() => second.WaitAsync(Limit));
        Assert.Equal(0, host.Traffic.Accepted);
        using var peer = Join(game, game.B);
        pilot.Submit(move);
        peer.Submit(new(game.Game, 0, "Skip"));
        await Read(pilot, Receipt, 0);
        await Read(pilot, State, 1);
        Assert.Equal(2, host.Traffic.PeakTurns);
        Assert.Equal(1, host.Traffic.PeakReady);
    }

    private sealed class Clock : TimeProvider
    {
        internal readonly List<ManualClock> Timers = [];
        internal long Now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Volatile.Read(ref Now);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualClock();
            Timers.Add(timer);
            return timer.CreateTimer(callback, state, dueTime, period);
        }
    }

    [Fact]
    public async Task AlarmQueuedDuringTheWinningTurnCannotReplayTheFinalStep()
    {
        var clock = new ManualClock();
        await using var host = await ServerHost.StartAsync(() =>
        {
            Scheduling.RegisterRoundRobin();
            Scheduling.RegisterQuantum(8, TimeSpan.MaxValue);
        }, new(clock: clock, readyCapacity: 1));
        var game = new Duel(host);
        var neighbor = new Duel(host, game);
        host.Advance(game.Game, new LocalOrder(game.A.PlayerId, "Fire", game.Ship));
        for (var n = 2; n <= 4; n++) host.Advance(game.Game);

        using var pilot = Join(game, game.A, 4);
        using var peer = Join(game, game.B, 4);
        // The alarm is posted before contact, but the same quantum commits the victory.
        host.Signal(game.Game, new Event(clock.Wake));
        pilot.Submit(new(game.Game, 4, "Skip"));
        peer.Submit(new(game.Game, 4, "Skip"));
        await Read(pilot, Receipt, 4);
        var final = await Read(pilot, State, 5);
        Assert.Equal(BattleOutcome.Victory(game.A.PlayerId), final.Battle!.Outcome);
        Assert.True(clock.Stopped);
        Assert.Equal(1, host.Advance(neighbor.Game).Number);
        Assert.Equal(1, host.Traffic.PeakAlarms);
        Assert.Equal(2, host.Traffic.Skipped);
        Assert.Equal(0, host.Traffic.TimedOut);
        Assert.False(pilot.Messages.TryRead(out _));
        Assert.False(pilot.Disconnected.IsCancellationRequested);
    }

    [Fact]
    public async Task AlarmsAreCoalescedAndOneFullMailboxRearmsTheOtherTimer()
    {
        var clock = new Clock();
        await using var host = await ServerHost.StartAsync(() => Scheduling.RegisterRoundRobin(),
            new(TimeSpan.FromMilliseconds(100), clock: clock, workerCapacity: 1));
        var a = new Duel(host);
        var b = new Duel(host, a);
        var c = new Duel(host, a);
        using var pilot = Join(a, a.A);
        using var peer = Join(b, b.A);
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var barrier = Task.Run(() => host.Signal(c.Game, new Event(() =>
        {
            held.SetResult();
            if (!resume.Task.Wait(Limit * 2)) throw new TimeoutException();
        })));
        try
        {
            await held.Task.WaitAsync(Limit);
            Volatile.Write(ref clock.Now, 100);
            clock.Timers[0].Wake();
            clock.Timers[0].Wake();
            clock.Timers[1].Wake();
            Assert.Equal(TimeSpan.FromMilliseconds(1), clock.Timers[1].Due);
        }
        finally { resume.TrySetResult(); }
        await barrier.WaitAsync(Limit);
        await Read(pilot, State, 1);
        clock.Timers[1].Wake();
        await Read(peer, State, 1);
        Assert.Equal(1, host.Traffic.PeakAlarms);
        Assert.Equal(4, host.Traffic.TimedOut);
    }

    [Fact]
    public void CapacitiesMustBePositive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new GameChannelOptions(routerCapacity: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GameChannelOptions(workerCapacity: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GameChannelOptions(commandCapacity: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GameChannelOptions(readyCapacity: 0));
    }
}
