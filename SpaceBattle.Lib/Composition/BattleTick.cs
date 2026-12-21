using SpaceBattle.Lib.Command;

namespace SpaceBattle.Lib;

public sealed record LocalOrder(string Participant, string Action, Guid ObjectId, params object[] Parameters);
public enum OrderStatus { Executed, Deferred, Rejected }
public sealed record OrderOutcome(Guid ObjectId, string Participant, string Action, OrderStatus Status, Exception? Error);
public enum BattleChangeKind { Order, Ready, Hit, Contacts }
public readonly record struct BattleChange(BattleChangeKind Kind, Guid? ObjectId = null,
    string? Action = null, string? Participant = null, Guid? OtherId = null);

public sealed class TickResult
{
    private readonly Dictionary<Guid, Vector> _positions;
    public long Number { get; }
    public BattleOutcome Outcome { get; }
    public string? Winner => Outcome.Winner;
    public IReadOnlyList<OrderOutcome> Orders { get; }
    public IReadOnlyList<Exception> Rejections => Orders.Select(o => o.Error).OfType<Exception>().ToArray();
    public IReadOnlyDictionary<Guid, Vector> Positions => _positions.ToDictionary(pair => pair.Key,
        pair => new Vector(pair.Value.Coordinates)).AsReadOnly();

    internal TickResult(long number, BattleOutcome outcome, List<OrderOutcome> outcomes)
    {
        Number = number;
        Outcome = outcome;
        Orders = outcomes.AsReadOnly();
        _positions = PositionSnapshot.Capture();
    }
}

internal sealed class BattleTick
{
    private readonly Queue<LocalOrder> _pending = new();
    private readonly HashSet<object> _moved = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, ICommand> _continuedMoves = new(ReferenceEqualityComparer.Instance);
    private ContactFrame? _frame;
    private bool _executing;
    internal bool Stopped { get; private set; }
    private BattleChange? _readyChange;
    private readonly Dictionary<object, Guid> _readyIds = new(ReferenceEqualityComparer.Instance);
    private bool _hitReported;
    private BattleOutcome _outcome;
    public TickResult Published { get; private set; } = null!;

    internal void Initialize()
    {
        Ioc.Resolve<ICommand>("Battle.ObserveFleets").Execute();
        var participants = Ioc.Resolve<IReadOnlyDictionary<string, string>>("Battle.Participants");
        var roster = new Dictionary<string, string>(participants, StringComparer.Ordinal).AsReadOnly();
        LocalGameComposition.Register("Battle.Roster", _ => roster);
        Published = new TickResult(0, BattleOutcome.InProgress, []);
    }

    internal void ObjectAppearing(Guid id, IDictionary<string, object> item) => _frame?.Include(id, item);

    public bool CanRepeat(object target, string action) => !IsMovement(action) || !_moved.Contains(target);

    internal void SkipCancelledRepeat() => _readyChange = null;

    internal static Action CaptureMovement(IDictionary<string, object> target) =>
        Ioc.Resolve<Action>("Battle.Movement.Capture", target);

    internal void RecordRepeat(object target, string action, ICommand shell, bool executed)
    {
        if (!_executing) return;
        _readyChange = executed ? new BattleChange(BattleChangeKind.Ready, _readyIds[target], action) : null;
        if (!IsMovement(action)) return;
        if (executed)
        {
            _moved.Add(target);
            _continuedMoves[target] = shell;
        }
        else if (_continuedMoves.TryGetValue(target, out var continuation))
        {
            PrioritizeDeferred(Ioc.Resolve<Queue<ICommand>>("Game.Queue"), shell, continuation);
        }
    }

    private static void PrioritizeDeferred(Queue<ICommand> queue, ICommand shell, ICommand continuation)
    {
        // A custom receiver can accept a send without putting it into this queue.
        if (!queue.Contains(continuation) || !queue.Contains(shell)) return;

        var count = queue.Count;
        for (var i = 0; i < count; i++)
        {
            var command = queue.Dequeue();
            if (ReferenceEquals(command, continuation)) queue.Enqueue(shell);
            if (!ReferenceEquals(command, shell)) queue.Enqueue(command);
        }
    }

    private static bool IsMovement(string action) => Ioc.Resolve<bool>("Battle.IsMovement", action);

    private void CheckActive()
    {
        if (Stopped)
            throw new InvalidOperationException("The battle is stopped.");
        if (_executing) throw new InvalidOperationException("Tick already in progress.");
    }

    internal void ExecuteImmediate(LocalOrder order)
    {
        CheckActive();
        var command = LocalGames.Build(order);
        var target = IsMovement(order.Action) ? RegisterIoCDependencyGameRegistry.Registry()[order.ObjectId] : null;
        try { ExecuteStep(command, target); }
        catch { Stopped = true; throw; }
    }

    private static Exception? ExecuteStep(ICommand command, IDictionary<string, object>? moving) =>
        Game.ExecuteCommand(command, moving == null ? null : CaptureMovement(moving));

    internal TickResult Advance(IEnumerable<LocalOrder> orders)
    {
        CheckActive();
        var incoming = orders.ToArray();
        var previous = Published;
        _executing = true;
        try
        {
            var queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
            var ready = queue.Count;
            var registry = RegisterIoCDependencyGameRegistry.Registry();
            foreach (var pair in registry) _readyIds[pair.Value] = pair.Key;
            Ioc.Resolve<ICommand>("Battle.Snapshot").Execute();
            var initial = Ioc.Resolve<Dictionary<Guid, Vector>>("Collision.Snapshot");
            _frame = new ContactFrame(initial);
            var outcomes = new List<OrderOutcome>();
            var batch = _pending.Concat(incoming).ToArray();
            _pending.Clear();
            foreach (var order in batch)
                outcomes.Add(ExecuteOrder(order, registry));

            for (var i = 0; i < ready && !_outcome.IsFinished; i++)
            {
                var command = queue.Dequeue();
                _readyChange = new BattleChange(BattleChangeKind.Ready);
                if (Game.ExecuteCommand(command) is null && _readyChange is { } change)
                    CheckOutcome(change);
            }

            if (!_outcome.IsFinished)
            {
                _hitReported = false;
                Ioc.Resolve<ICommand>("Battle.Contacts", initial, _frame).Execute();
                if (!_hitReported) CheckOutcome(new BattleChange(BattleChangeKind.Contacts));
            }

            if (_outcome.IsFinished)
            {
                for (var i = 0; i < outcomes.Count; i++)
                    if (outcomes[i].Status == OrderStatus.Deferred)
                        outcomes[i] = outcomes[i] with { Status = OrderStatus.Rejected, Error = FinishedError() };
            }
            Published = new TickResult(previous.Number + 1, _outcome, outcomes);
            return Published;
        }
        catch { Stopped = true; throw; }
        finally
        {
            _moved.Clear();
            _readyIds.Clear();
            _continuedMoves.Clear();
            _frame = null;
            _executing = false;
        }
    }

    internal void Close()
    {
        Stopped = true;
        _pending.Clear();
        Ioc.Resolve<Queue<ICommand>>("Game.Queue").Clear();
    }

    private OrderOutcome ExecuteOrder(LocalOrder order, Dictionary<Guid, IDictionary<string, object>> registry)
    {
        OrderOutcome Report(OrderStatus status, Exception? error = null) =>
            new(order.ObjectId, order.Participant, order.Action, status, error);

        if (_outcome.IsFinished)
            return Report(OrderStatus.Rejected, FinishedError());

        ICommand command;
        try { command = LocalGames.Build(order); }
        catch (Exception error) { return Report(OrderStatus.Rejected, error); }

        var target = IsMovement(order.Action) ? registry[order.ObjectId] : null;
        if (target != null && _moved.Contains(target))
        {
            _pending.Enqueue(order with { Parameters = order.Parameters.ToArray() });
            return Report(OrderStatus.Deferred);
        }

        var failure = ExecuteStep(command, target);
        if (failure != null) return Report(OrderStatus.Rejected, failure);
        if (target != null) _moved.Add(target);
        CheckOutcome(new BattleChange(BattleChangeKind.Order, order.ObjectId, order.Action, order.Participant));
        return Report(OrderStatus.Executed);
    }

    private static InvalidOperationException FinishedError() => new("The battle has finished.");

    internal bool CommitHit(Guid projectile, Guid target)
    {
        _hitReported = true;
        CheckOutcome(new BattleChange(BattleChangeKind.Hit, projectile, "Hit", OtherId: target));
        return _outcome.IsFinished;
    }

    private void CheckOutcome(BattleChange change) => _outcome = Ioc.Resolve<BattleOutcome>("Battle.Evaluate", change);
}
