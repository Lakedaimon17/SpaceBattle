using SpaceBattle.Lib;

namespace SpaceBattle.Server;

// HostSessions serializes assignment and lookup. No worker waits under that lock.
internal sealed class GameOwners
{
    private readonly Dictionary<Guid, GameAddress> _games = [];
    private readonly List<GameLoop> _workers = [];
    private readonly Func<Guid> _nextId;

    internal GameOwners(int count, Func<GameLoop> create, Action<int>? initialize, Func<Guid> nextId)
    {
        _nextId = nextId;
        try
        {
            for (var index = 0; index < count; index++)
            {
                var loop = create();
                _workers.Add(loop);
                if (initialize is not null)
                    loop.Invoke(() => { initialize(index); return true; });
            }
        }
        catch
        {
            RequestStop();
            Join();
            throw;
        }
    }

    internal void Configure(GameChannelOptions options, ChannelCounters counters)
    {
        foreach (var worker in _workers) worker.Configure(options, counters);
    }

    internal void Assign(LocalParticipation service, Guid proposal)
    {
        var id = _nextId();
        var address = new GameAddress(id, _workers[_games.Count % _workers.Count]);
        service.Assign(Guid.NewGuid(), proposal, id);
        // Proposal readers cannot see the assignment until this address is also published.
        _games.Add(id, address);
    }

    internal GameAddress this[Guid id] => _games[id];

    internal void CheckCaller()
    {
        foreach (var worker in _workers) worker.CheckCaller();
    }

    internal Task StopAsync()
    {
        RequestStop();
        // The caller can be the producer that will release an in-flight command.
        return Task.Run(Join);
    }

    private void RequestStop()
    {
        // Wake all sleepers and close every input before waiting for any worker.
        foreach (var worker in _workers) worker.RequestStop();
    }

    private void Join()
    {
        for (var i = _workers.Count - 1; i >= 0; i--) _workers[i].Join();
        foreach (var address in _games.Values) address.Close();
        _games.Clear();
    }
}

// One lock per full game ID also covers synchronous hosts and off-worker disconnects.
internal sealed class GameAddress(Guid id, GameLoop loop)
{
    private readonly object _gate = new();
    private ReceiptJournal? _journal;
    private GameRoute? _route;
    private bool _closed;

    private T Use<T>(Func<T> action)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            return action();
        }
    }

    internal TickResult? Drive(LocalParticipation service, LocalOrder[] orders, ICommand? signal)
    {
        bool DeferToNetwork()
        {
            if (_route is not { WaitingForReplies: true }) return false;
            if (signal is null) throw new InvalidOperationException("A network step is already open.");
            service.Games.Schedule(id, signal);
            return true;
        }

        TickResult? Run() => Use(() =>
        {
            // The first agent may have joined between admission and dispatch.
            if (DeferToNetwork()) return null;
            if (signal is not null) service.Games.Schedule(id, signal);
            if (_route is not null) return _route.AdvanceLocal(orders);
            return service.Games.Advance(id, orders);
        });

        var reason = signal is null ? DispatchReason.Local : DispatchReason.Event;
        var pending = loop.Invoke(() => Use(() => DeferToNetwork()
            ? Task.FromResult<TickResult?>(null) : loop.Local(id, reason, Run)));
        return pending.GetAwaiter().GetResult();
    }

    internal IGameSubscription Subscribe(LocalParticipation service, PlayerContext player, GameRole role,
        long? lastSeen, GameChannelOptions channel, ChannelCounters counters) => loop.Invoke(() => Use(() =>
    {
        ArgumentOutOfRangeException.ThrowIfNegative(lastSeen.GetValueOrDefault(), nameof(lastSeen));
        var agent = role switch
        {
            GameRole.Agent => service.GetAgentState(player, id),
            GameRole.Observer => null,
            _ => throw new ArgumentOutOfRangeException(nameof(role))
        };
        var battle = agent?.Battle ?? service.Observe(id);
        _journal ??= new ReceiptJournal(channel.ReceiptSteps);
        _route ??= new GameRoute(_gate, service, channel, id, _journal, counters, loop, () => _route = null);
        return _route.Attach(player, battle, agent, lastSeen);
    }));

    internal void Close()
    {
        lock (_gate)
        {
            _closed = true;
            _route?.Close();
        }
    }
}
