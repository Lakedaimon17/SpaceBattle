namespace SpaceBattle.Lib;

// One executor can serve successive turns. Only the limits and the clock are shared.
public sealed class QuantumExecutor
{
    private readonly TimeProvider _clock;
    private readonly int _commandLimit;

    private QuantumExecutor(TimeProvider clock, int commandLimit)
    {
        _clock = clock;
        _commandLimit = commandLimit;
    }

    public static void Register(int commandLimit = int.MaxValue, TimeProvider? clock = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(commandLimit, 1);
        var executor = new QuantumExecutor(clock ?? TimeProvider.System, commandLimit);
        LocalGameComposition.Register("Server.Quantum", _ => executor);
    }

    internal static QuantumExecutor ForCurrentGame()
    {
        try { return Ioc.Resolve<QuantumExecutor>("Server.Quantum"); }
        // A standalone Game(scope) predating the host only registers the queue and Command.Time.
        catch (Exception error) when (RequiredDependency.IsMissing(error))
        {
            return new QuantumExecutor(TimeProvider.System, int.MaxValue);
        }
    }

    internal void ExecuteQueue() => Run(Ioc.Resolve<TimeSpan>("Command.Time"),
        () => Ioc.Resolve<Func<int>>("Game.Queue.Count")() > 0,
        () => Command.Game.ExecuteCommand(Ioc.Resolve<ICommand>("Game.Queue.Take")));

    public void Run(TimeSpan budget, Func<bool> hasWork, Action executeNext)
    {
        // Preserve the legacy first turn at zero. Never start a second command at the boundary.
        if (budget < TimeSpan.Zero) return;
        for (var left = _commandLimit; left > 0 && hasWork(); left--)
        {
            var start = Timestamp();
            executeNext();
            // A broken clock must not strand the caller or grant an unbounded visit.
            if (start is null || Timestamp() is not long end) break;
            var elapsed = _clock.GetElapsedTime(start.Value, end);
            if (elapsed >= budget) break;
            budget -= elapsed;
        }
    }

    private long? Timestamp()
    {
        try { return _clock.GetTimestamp(); }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceError("Quantum clock: {0}", error);
            return null;
        }
    }
}
