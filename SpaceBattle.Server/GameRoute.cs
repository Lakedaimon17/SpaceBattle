using System.Threading.Channels;
using SpaceBattle.Lib;

namespace SpaceBattle.Server;

// Admission and busy notifications bypass the per-game lock.
internal sealed class GameRoute(object gate, LocalParticipation service, GameChannelOptions options,
    Guid id, ReceiptJournal journal, ChannelCounters counters, GameLoop loop, Action release) : ICommand
{
    private int _inputDepth;
    private long _published;
    private readonly HashSet<Subscription> _clients = [];
    private StepReceiver? _step;
    private ITimer? _timer;
    private bool _queued;

    internal IGameSubscription Attach(PlayerContext player, ObserverFrame battle, AgentFrame? agent, long? lastSeen)
    {
        Volatile.Write(ref _published, battle.Number);
        if (agent is not null && _step is null && !battle.Outcome.IsFinished)
        {
            _timer = options.Clock.CreateTimer(OnDeadline, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            Open();
        }
        var state = _step?.Poll();
        var client = new Subscription(this, agent is null ? null : player, options.Capacity, lastSeen, counters);
        _clients.Add(client);
        // A delayed timer must not give the new connection a request for an expired step.
        if (state == StepState.Ready) CheckReady();
        else Publish(client, battle, agent, state == StepState.Claimed);
        return client;
    }

    private void Open()
    {
        _step = service.OpenStep(id, options.Window);
        Schedule();
    }

    private void Schedule() =>
        _timer!.Change(TimeSpan.FromMilliseconds(Math.Ceiling(_step!.Remaining.TotalMilliseconds)), Timeout.InfiniteTimeSpan);

    private static void RetryDeadline(ITimer timer) =>
        timer.Change(TimeSpan.FromMilliseconds(1), Timeout.InfiniteTimeSpan);

    private void OnDeadline(object? state)
    {
        var timer = Volatile.Read(ref _timer);
        if (timer is not null && !loop.Alarm(CheckDeadline)) RetryDeadline(timer);
    }

    private void CheckDeadline()
    {
        lock (gate)
        {
            // Change/Dispose need not retract an already queued callback.
            if (_step is null) return;
            CheckReady();
        }
    }

    private void Publish(Subscription client, ObserverFrame battle, AgentFrame? agent, bool claimed = false)
    {
        var restored = client.LastSeen is long seen && client.Player is { } player
            ? journal.Find(seen, player.PlayerId)?.Receipt : null;
        if (claimed && client.Player is not null) restored ??= _step!.ReceiptFor(client.Player);
        client.LastSeen = null;
        client.Write(new(GameMessageType.State, id, battle.Number, battle, agent?.Ships, agent?.Outcomes,
            Receipt: restored));
        if (agent is not null && _step is not null && !claimed)
            client.Write(new(GameMessageType.Request, id, battle.Number,
                RemainingMs: (long)Math.Ceiling(_step.Remaining.TotalMilliseconds),
                Receipt: _step.ReceiptFor(client.Player!)));
    }

    private void Broadcast(ObserverFrame battle)
    {
        Volatile.Write(ref _published, battle.Number);
        foreach (var client in _clients.ToArray())
            Publish(client, battle, client.Player is null ? null : service.GetAgentState(client.Player, id));
    }

    internal bool WaitingForReplies => _step is not null;

    internal TickResult AdvanceLocal(LocalOrder[] orders)
    {
        var tick = service.Games.Advance(id, orders);
        Broadcast(service.Observe(id));
        return tick;
    }

    private void Receive(Subscription client, GameReply? reply)
    {
        void Busy() => client.Write(new(GameMessageType.Error, id, Volatile.Read(ref _published), Code: "busy"));
        if (!counters.TryEnter(ref _inputDepth, options))
        {
            Busy();
            return;
        }
        var result = loop.Post(() =>
        {
            try { Process(client, reply); }
            finally { counters.Leave(ref _inputDepth); }
        });
        if (result == PostResult.Posted) return;
        counters.Leave(ref _inputDepth);
        ObjectDisposedException.ThrowIf(result == PostResult.Closed, this);
        counters.Refuse(BufferLimit.Worker);
        Busy();
    }

    private void Process(Subscription client, GameReply? reply)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(!_clients.Contains(client), client);
            counters.Delivered();
            void Error(string code) => client.Write(new(GameMessageType.Error, id, service.Observe(id).Number, Code: code));
            if (reply is null) { Error("invalid_reply"); return; }
            if (client.Player is null || reply.GameId != id) { Error("forbidden"); return; }
            if (_step is null || reply.Step < _step.Number)
            {
                var previous = journal.Find(reply.Step, client.Player.PlayerId);
                if (previous is null) Error("closed");
                else if (previous.Reply != reply) Error("conflict");
                else
                {
                    counters.Repeat();
                    client.Write(new(GameMessageType.Receipt, id, reply.Step, Receipt: previous.Receipt));
                }
                return;
            }

            var limit = BufferLimit.Commands;
            bool Reserve()
            {
                limit = BufferLimit.Ready;
                return loop.ReserveStep(id);
            }
            ReplyDecision? decision;
            try { decision = _step.TryReceive(client.Player, reply, Reserve); }
            catch (FormatException) { Error("invalid_reply"); return; }
            catch (UnauthorizedAccessException) { Error("forbidden"); return; }
            if (decision is null)
            {
                counters.Refuse(limit);
                Error("busy");
                return;
            }
            if (decision.Status == ReplyStatus.Accepted)
            {
                // Still under the same gate as the receiver's seat reservation.
                if (journal.Record(reply, decision)) counters.Accepted(_step.AnswerCount);
                else counters.Repeat();
                client.Write(new(GameMessageType.Receipt, id, decision.Step, Receipt: decision));
            }
            else Error(decision.Status.ToString().ToLowerInvariant());
            CheckReady();
        }
    }

    private void CheckReady()
    {
        try
        {
            if (_queued) return;
            if (_step!.Poll() != StepState.Ready)
            {
                Schedule();
                return;
            }
            // A silent game has no receipt reservation. Retry its deadline without
            // growing a second queue or taking a slot from an admitted game.
            if (!loop.ReserveStep(id))
            {
                RetryDeadline(_timer!);
                return;
            }
            _queued = true;
            loop.Ready(id, _step.AllAnswered ? DispatchReason.Answers : DispatchReason.Deadline,
                this, _step.Window - _step.Remaining);
        }
        catch (Exception error) { Fail(error); }
    }

    void ICommand.Execute()
    {
        lock (gate)
        {
            try
            {
                var battle = loop.IsScheduled ? service.AdvanceStepCommand(_step!) : service.AdvanceStep(_step!);
                if (battle is null)
                {
                    // Keep the reservation through every yield, including duplicate replies and alarms.
                    loop.Ready(id, DispatchReason.Continuation, this);
                    return;
                }
                _queued = false;
                loop.Release(id);
                journal.Published(battle.Number);
                if (battle.Outcome.IsFinished) StopStep();
                else Open();
                Broadcast(battle);
            }
            catch (Exception error) { Fail(error); }
        }
    }

    private void Fail(Exception error)
    {
        System.Diagnostics.Trace.TraceError("Game {0} stopped during step processing. {1}", id, error);
        Close();
    }

    private void StopStep()
    {
        loop.Release(id);
        _step = null;
        _timer?.Dispose();
        _timer = null;
        ReleaseIfIdle();
    }

    private void ReleaseIfIdle()
    {
        if (_clients.Count == 0 && _step is null) release();
    }

    internal void Close()
    {
        StopStep();
        foreach (var client in _clients.ToArray()) client.Abort();
    }

    private void Detach(Subscription client)
    {
        lock (gate)
        {
            if (_clients.Remove(client)) ReleaseIfIdle();
        }
    }

    private sealed class Subscription(GameRoute owner, PlayerContext? player, int capacity, long? lastSeen,
        ChannelCounters traffic) : IGameSubscription
    {
        private readonly SubscriptionOutput _output = new(capacity, traffic);
        private readonly CancellationTokenSource _disconnect = new();
        internal PlayerContext? Player => player;
        internal long? LastSeen { get; set; } = lastSeen;
        public ChannelReader<GameMessage> Messages => _output;
        public CancellationToken Disconnected => _disconnect.Token;
        public void Submit(GameReply reply) => owner.Receive(this, reply);
        public void InvalidMessage() => owner.Receive(this, null);

        internal void Write(GameMessage message)
        {
            if (!_output.TryWrite(message)) Abort();
        }

        internal void Abort()
        {
            Dispose();
            // Cancellation callbacks may touch a socket. Never run them inline under the game lock.
            _ = _disconnect.CancelAsync();
        }

        public void Dispose()
        {
            owner.Detach(this);
            _output.Complete();
        }
    }
}
