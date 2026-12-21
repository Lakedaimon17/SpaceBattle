using System.Threading.Channels;
using SpaceBattle.Lib;

namespace SpaceBattle.Server;

// Admission and busy notifications bypass the host lock.
internal sealed class GameRoute(object gate, LocalParticipation service, GameChannelOptions options,
    Guid id, ReceiptJournal journal, ChannelCounters counters, Action release)
{
    private int _inputDepth;
    private long _published;
    private readonly HashSet<Subscription> _clients = [];
    private StepReceiver? _step;
    private ITimer? _timer;

    internal IGameSubscription Attach(PlayerContext player, ObserverFrame battle, AgentFrame? agent, long? lastSeen)
    {
        Volatile.Write(ref _published, battle.Number);
        if (agent is not null && _step is null && !battle.Outcome.IsFinished)
        {
            _timer = options.Clock.CreateTimer(OnDeadline, null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            Open();
        }
        var ready = _step?.Poll() == StepState.Ready;
        var client = new Subscription(this, agent is null ? null : player, options.Capacity, lastSeen, counters);
        _clients.Add(client);
        // A delayed timer must not give the new connection a request for an expired step.
        if (ready) Advance();
        else Publish(client, battle, agent);
        return client;
    }

    private void Open()
    {
        _step = service.OpenStep(id, options.Window);
        Schedule();
    }

    private void Schedule() =>
        _timer!.Change(TimeSpan.FromMilliseconds(Math.Ceiling(_step!.Remaining.TotalMilliseconds)), Timeout.InfiniteTimeSpan);

    private void OnDeadline(object? state)
    {
        lock (gate)
        {
            // Change/Dispose need not retract an already queued callback.
            if (_step is null) return;
            Advance();
        }
    }

    private void Publish(Subscription client, ObserverFrame battle, AgentFrame? agent)
    {
        var restored = client.LastSeen is long seen && client.Player is { } player
            ? journal.Find(seen, player.PlayerId)?.Receipt : null;
        client.LastSeen = null;
        client.Write(new(GameMessageType.State, id, battle.Number, battle, agent?.Ships, agent?.Outcomes,
            Receipt: restored));
        if (agent is not null && _step is not null)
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
        if (_step is not null) throw new InvalidOperationException("A network step is already open.");
        var tick = service.Games.Advance(id, orders);
        Broadcast(service.Observe(id));
        return tick;
    }

    private void Receive(Subscription client, GameReply? reply)
    {
        if (!counters.TryEnter(ref _inputDepth, options.InputCapacity))
        {
            client.Write(new(GameMessageType.Error, id, Volatile.Read(ref _published), Code: "busy"));
            return;
        }
        try { Process(client, reply); }
        finally { counters.Leave(ref _inputDepth); }
    }

    private void Process(Subscription client, GameReply? reply)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(!_clients.Contains(client), client);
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
                    client.Write(new(GameMessageType.Receipt, id, reply.Step, Receipt: previous.Receipt));
                }
                return;
            }

            ReplyDecision decision;
            try { decision = _step.Receive(client.Player, reply); }
            catch (FormatException) { Error("invalid_reply"); return; }
            catch (UnauthorizedAccessException) { Error("forbidden"); return; }
            if (decision.Status == ReplyStatus.Accepted)
            {
                // Still under the same gate as the receiver's seat reservation.
                if (journal.Record(reply, decision)) counters.Accepted();
                client.Write(new(GameMessageType.Receipt, id, decision.Step, Receipt: decision));
            }
            else Error(decision.Status.ToString().ToLowerInvariant());
            Advance();
        }
    }

    private void Advance()
    {
        try
        {
            var battle = service.AdvanceStep(_step!);
            if (battle is null)
            {
                Schedule();
                return;
            }
            journal.Published(battle.Number);
            if (battle.Outcome.IsFinished) StopStep();
            else Open();
            Broadcast(battle);
        }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceError("Game {0} stopped during step processing. {1}", id, error);
            Close();
        }
    }

    private void StopStep()
    {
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
