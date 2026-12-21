using System.Diagnostics;
using SpaceBattle.Lib;

namespace SpaceBattle.Server;

public enum DispatchReason { Idle, Answers, Deadline, Event, Local, Continuation }
public readonly record struct SchedulerEvent(Guid GameId, DispatchReason Reason, int ThreadId, int PendingInputs)
{
    public TimeSpan AnswerWait { get; init; }
    public TimeSpan QueueWait { get; init; }
}

public static class Scheduling
{
    internal const string Key = "Server.Scheduler";
    internal const string Routes = "Server.Routes";

    internal static void RegisterDefaults()
    {
        RegisterQuantum(1, TimeSpan.MaxValue);
        Register(() => new GameLoop());
        RegisterRoutes(1, null);
        RegisterGameIds(Guid.NewGuid);
    }

    public static void RegisterGameIds(Func<Guid> next)
    {
        ArgumentNullException.ThrowIfNull(next);
        Ioc.Resolve<App.ICommand>("IoC.Register", "Server.GameId", (object[] _) => next).Execute();
    }

    public static void RegisterWorkers(int workerCount, int inputBatch = 8,
        Action<SchedulerEvent>? observe = null, Action<int>? initializeWorker = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(workerCount, 1);
        RegisterRoundRobin(inputBatch, observe);
        RegisterRoutes(workerCount, initializeWorker);
    }

    private static void RegisterRoutes(int count, Action<int>? initialize) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", Routes, (object[] _) =>
            new GameOwners(count, () => Ioc.Resolve<GameLoop>(Key), initialize,
                Ioc.Resolve<Func<Guid>>("Server.GameId"))).Execute();

    public static void RegisterQuantum(int commandLimit, TimeSpan budget, TimeProvider? clock = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(budget, TimeSpan.Zero);
        QuantumExecutor.Register(commandLimit, clock);
        Func<object[], object> duration = _ => budget;
        Ioc.Resolve<App.ICommand>("IoC.Register", "Command.Time", duration).Execute();
    }

    // Called in the host's child scope. The optional observer runs on the worker.
    public static void RegisterRoundRobin(int inputBatch = 8, Action<SchedulerEvent>? observe = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(inputBatch, 1);
        Register(() => new GameLoop(inputBatch, observe,
            Ioc.Resolve<QuantumExecutor>("Server.Quantum"), Ioc.Resolve<TimeSpan>("Command.Time")));
    }

    private static void Register(Func<GameLoop> create) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", Key, (object[] _) => create()).Execute();
}

public sealed class GameBusyException() : InvalidOperationException("The game scheduler is full.");

internal enum PostResult { Posted, Full, Closed }

// Only incoming work crosses threads. The ready list and per-game queues belong to the worker.
internal sealed class GameLoop
{
    private readonly Queue<Action> _input = [];
    private readonly HashSet<Action> _alarms = [];
    private readonly Queue<Guid> _rotation = [];
    private readonly record struct Turn(DispatchReason Reason, ICommand Work, long Enqueued, TimeSpan AnswerWait);
    private readonly Dictionary<Guid, Queue<Turn>> _ready = [];
    private readonly Thread? _worker;
    private readonly int _batch;
    private readonly QuantumExecutor? _quantum;
    private readonly TimeSpan _budget;
    private readonly Action<SchedulerEvent>? _observe;
    private volatile bool _closing;
    private readonly HashSet<Guid> _slots = [];
    private GameChannelOptions _options = new();
    private ChannelCounters _counters = new();

    internal void Configure(GameChannelOptions options, ChannelCounters counters)
    {
        _options = options;
        _counters = counters;
    }

    internal GameLoop() { }

    internal bool IsScheduled => _worker is not null;

    internal GameLoop(int batch, Action<SchedulerEvent>? observe, QuantumExecutor quantum, TimeSpan budget)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(budget, TimeSpan.Zero);
        _batch = batch;
        _observe = observe;
        _quantum = quantum;
        _budget = budget;
        _worker = new Thread(Run) { IsBackground = true, Name = "SpaceBattle" };
        _worker.Start();
    }

    internal PostResult Post(Action input, bool frame = true)
    {
        if (_worker is null)
        {
            if (_closing) return PostResult.Closed;
            _counters.Admitted();
            input();
            return PostResult.Posted;
        }
        lock (_input)
        {
            if (_closing) return PostResult.Closed;
            if (_input.Count == _options.WorkerCapacity) return PostResult.Full;
            _input.Enqueue(input);
            if (frame) _counters.Admitted();
            _counters.Worker(_input.Count);
            Monitor.Pulse(_input);
            return PostResult.Posted;
        }
    }

    internal bool Alarm(Action check)
    {
        if (_worker is null) { check(); return true; }
        lock (_input)
        {
            if (_closing || _alarms.Contains(check)) return true;
            if (_alarms.Count == _options.WorkerCapacity) return false;
            _alarms.Add(check);
            _counters.Alarms(_alarms.Count);
            Monitor.Pulse(_input);
            return true;
        }
    }

    private sealed class Request<T>(Func<T> run) : ICommand
    {
        internal readonly TaskCompletionSource<T> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Execute()
        {
            try { Result.SetResult(run()); }
            catch (Exception error) { Result.SetException(error); }
        }
    }

    internal void CheckCaller()
    {
        if (Thread.CurrentThread == _worker)
            throw new InvalidOperationException("The game worker cannot wait for itself.");
    }

    // The caller waits outside the host gate. Never block this worker on its own turn.
    internal T Invoke<T>(Func<T> operation)
    {
        if (_worker is null) return operation();
        CheckCaller();
        var request = new Request<T>(operation);
        var result = Post(request.Execute, frame: false);
        ObjectDisposedException.ThrowIf(result == PostResult.Closed, this);
        if (result == PostResult.Full) throw new GameBusyException();
        return request.Result.Task.GetAwaiter().GetResult();
    }

    internal Task<T> Local<T>(Guid game, DispatchReason reason, Func<T> operation)
    {
        var request = new Request<T>(operation);
        Ready(game, reason, request);
        return request.Result.Task;
    }

    // Reserve before a positive receipt, but enqueue only when the step is ready.
    // Earlier trusted requests must drain before an agent can take their place.
    internal bool ReserveStep(Guid game) => !_ready.ContainsKey(game) && Reserve(game);

    private bool Reserve(Guid game)
    {
        lock (_slots)
        {
            if (_slots.Contains(game)) return true;
            if (_slots.Count == _options.ReadyCapacity) return false;
            _slots.Add(game);
            _counters.Reserved(_slots.Count);
            return true;
        }
    }

    internal void Release(Guid game)
    {
        lock (_slots) _slots.Remove(game);
    }

    internal void Ready(Guid game, DispatchReason reason, ICommand work, TimeSpan answerWait = default)
    {
        if (_worker is null) { work.Execute(); return; }
        if (!_ready.TryGetValue(game, out var turns))
        {
            if (!Reserve(game)) throw new GameBusyException();
            _ready.Add(game, turns = new());
            _rotation.Enqueue(game);
        }
        if (turns.Count == _options.CommandCapacity) throw new GameBusyException();
        turns.Enqueue(new(reason, work, Stopwatch.GetTimestamp(), answerWait));
        _counters.Ready(_ready.Count, turns.Count);
    }

    private void Report(Guid game, Turn turn)
    {
        var selected = Stopwatch.GetTimestamp();
        int pending;
        lock (_input) pending = _input.Count;
        try
        {
            _observe?.Invoke(new(game, turn.Reason, Environment.CurrentManagedThreadId, pending)
            {
                AnswerWait = turn.AnswerWait,
                QueueWait = turn.Reason == DispatchReason.Idle ? default :
                    Stopwatch.GetElapsedTime(turn.Enqueued, selected)
            });
        }
        catch (Exception error) { System.Diagnostics.Trace.TraceError("Scheduler observer: {0}", error); }
    }

    private void Run()
    {
        while (true)
        {
            for (var i = 0; i < _batch; i++)
            {
                Action? input;
                lock (_input) if (!_input.TryDequeue(out input)) break;
                try { input(); }
                catch (Exception error) { System.Diagnostics.Trace.TraceError("Delivery: {0}", error); }
            }
            Action[] alarms;
            lock (_input)
            {
                alarms = [.. _alarms];
                _alarms.Clear();
            }
            foreach (var check in alarms) check();

            if (_rotation.TryDequeue(out var game))
            {
                var turns = _ready[game];
                Report(game, turns.Peek());
                _quantum!.Run(_budget, () => turns.Count > 0, () => turns.Dequeue().Work.Execute());
                if (turns.Count == 0)
                {
                    _ready.Remove(game);
                    Release(game);
                }
                else _rotation.Enqueue(game);
                continue;
            }

            // A producer can arrive between the idle notification and Wait.
            lock (_input) if (_input.Count != 0) continue;
            Report(Guid.Empty, default);
            lock (_input)
            {
                if (_input.Count != 0 || _alarms.Count != 0) continue;
                if (_closing) return;
                Monitor.Wait(_input);
            }
        }
    }

    internal void RequestStop()
    {
        lock (_input)
        {
            _closing = true;
            Monitor.Pulse(_input);
        }
    }

    internal void Join() => _worker?.Join();
}
