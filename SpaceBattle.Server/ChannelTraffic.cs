using SpaceBattle.Lib;

namespace SpaceBattle.Server;

public readonly record struct ChannelTraffic(long Admitted, long Busy, long Accepted,
    int PeakInput, int PeakOutput)
{
    public long Offered { get; init; }
    public long Delivered { get; init; }
    public long Repeated { get; init; }
    public long Executed { get; init; }
    public long Rejected { get; init; }
    public long Skipped { get; init; }
    public long TimedOut { get; init; }
    public long RouterBusy { get; init; }
    public long WorkerBusy { get; init; }
    public long GameBusy { get; init; }
    public long CommandBusy { get; init; }
    public long ReadyBusy { get; init; }
    public long OutputFull { get; init; }
    public int PeakRouter { get; init; }
    public int PeakWorker { get; init; }
    public int PeakAlarms { get; init; }
    public int PeakAnswers { get; init; }
    public int PeakCommands { get; init; }
    public int PeakTurns { get; init; }
    public int PeakReserved { get; init; }
    public int PeakReady { get; init; }
}

internal enum BufferLimit { Router, Worker, Game, Commands, Ready }

internal sealed class ChannelCounters
{
    private readonly object _sync = new();
    private ChannelTraffic _totals;
    private int _router;

    internal ChannelTraffic Snapshot { get { lock (_sync) return _totals; } }

    // Incoming frames hold their host and game slots until the owner finishes delivery.
    internal bool TryEnter(ref int localDepth, GameChannelOptions options)
    {
        lock (_sync)
        {
            _totals = _totals with { Offered = _totals.Offered + 1 };
            if (_router == options.RouterCapacity) return Refuse(BufferLimit.Router);
            if (localDepth == options.InputCapacity) return Refuse(BufferLimit.Game);
            _totals = _totals with
            {
                PeakRouter = Math.Max(_totals.PeakRouter, ++_router),
                PeakInput = Math.Max(_totals.PeakInput, ++localDepth)
            };
            return true;
        }
    }

    internal bool Refuse(BufferLimit limit)
    {
        lock (_sync)
        {
            var t = _totals with { Busy = _totals.Busy + 1 };
            _totals = limit switch
            {
                BufferLimit.Router => t with { RouterBusy = t.RouterBusy + 1 },
                BufferLimit.Worker => t with { WorkerBusy = t.WorkerBusy + 1 },
                BufferLimit.Game => t with { GameBusy = t.GameBusy + 1 },
                BufferLimit.Commands => t with { CommandBusy = t.CommandBusy + 1 },
                _ => t with { ReadyBusy = t.ReadyBusy + 1 }
            };
            return false;
        }
    }

    internal void Leave(ref int localDepth)
    {
        lock (_sync) { _router--; localDepth--; }
    }

    internal void Admitted()
    {
        lock (_sync) _totals = _totals with { Admitted = _totals.Admitted + 1 };
    }

    internal void Delivered()
    {
        lock (_sync) _totals = _totals with { Delivered = _totals.Delivered + 1 };
    }

    internal void Accepted(int answers)
    {
        lock (_sync) _totals = _totals with
        {
            Accepted = _totals.Accepted + 1, PeakAnswers = Math.Max(_totals.PeakAnswers, answers)
        };
    }

    internal void Repeat()
    {
        lock (_sync) _totals = _totals with { Repeated = _totals.Repeated + 1 };
    }

    // Count private outcomes once per publication, independently of live subscribers.
    internal void Published(StepProjection projection)
    {
        lock (_sync)
        {
            foreach (var agent in projection.Agents.Values)
                foreach (var outcome in agent.Outcomes)
                    _totals = outcome.Effect switch
                    {
                        ReplyEffect.Executed => _totals with { Executed = _totals.Executed + 1 },
                        ReplyEffect.Rejected => _totals with { Rejected = _totals.Rejected + 1 },
                        ReplyEffect.Skipped => _totals with { Skipped = _totals.Skipped + 1 },
                        ReplyEffect.TimedOut => _totals with { TimedOut = _totals.TimedOut + 1 },
                        _ => _totals // Deferred still owns its receipt.
                    };
        }
    }

    internal void Worker(int depth)
    {
        lock (_sync) _totals = _totals with { PeakWorker = Math.Max(_totals.PeakWorker, depth) };
    }

    internal void Alarms(int depth)
    {
        lock (_sync) _totals = _totals with { PeakAlarms = Math.Max(_totals.PeakAlarms, depth) };
    }

    internal void Commands(int depth)
    {
        lock (_sync) _totals = _totals with { PeakCommands = Math.Max(_totals.PeakCommands, depth) };
    }

    internal void Reserved(int depth)
    {
        lock (_sync) _totals = _totals with { PeakReserved = Math.Max(_totals.PeakReserved, depth) };
    }

    internal void Ready(int games, int commands)
    {
        lock (_sync) _totals = _totals with
        {
            PeakReady = Math.Max(_totals.PeakReady, games), PeakTurns = Math.Max(_totals.PeakTurns, commands)
        };
    }

    internal void ObserveOutput(int depth)
    {
        lock (_sync) _totals = _totals with { PeakOutput = Math.Max(_totals.PeakOutput, depth) };
    }

    internal void Overflow()
    {
        lock (_sync) _totals = _totals with { OutputFull = _totals.OutputFull + 1 };
    }
}
