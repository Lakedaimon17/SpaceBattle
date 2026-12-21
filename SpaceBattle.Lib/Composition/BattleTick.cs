using SpaceBattle.Lib.Command;

namespace SpaceBattle.Lib;

public sealed record LocalOrder(string Participant, string Action, Guid ObjectId, params object[] Parameters)
{
    internal ReplyDecision? Receipt { get; init; }
}
public enum OrderStatus { Executed, Deferred, Rejected }
internal sealed class OrderRejectedException(string message, OrderFailure reason = OrderFailure.RuleRejected)
    : InvalidOperationException(message)
{
    internal OrderFailure Reason { get; } = reason;
}
public sealed record OrderOutcome(Guid ObjectId, string Participant, string Action, OrderStatus Status, Exception? Error)
{
    internal ReplyDecision? Receipt { get; init; }
}
public enum BattleChangeKind { Order, Ready, Hit, Contacts }
public readonly record struct BattleChange(BattleChangeKind Kind, Guid? ObjectId = null,
    string? Action = null, string? Participant = null, Guid? OtherId = null)
{
    public IReadOnlyList<(Guid Projectile, Guid Target)>? Hits { get; init; }
    public IReadOnlyList<FrameContact>? Reactions { get; init; }
}

public sealed class TickResult
{
    private readonly Dictionary<Guid, Vector> _positions;
    public long Number { get; }
    public BattleOutcome Outcome { get; }
    public CollisionReport? Collisions { get; }
    public string? Winner => Outcome.Winner;
    public IReadOnlyList<OrderOutcome> Orders { get; }
    public IReadOnlyList<(Guid Projectile, Guid Target)> Hits { get; }
    public IReadOnlyList<Exception> Rejections => Orders.Select(o => o.Error).OfType<Exception>().ToArray();
    public IReadOnlyDictionary<Guid, Vector> Positions => _positions.ToDictionary(pair => pair.Key,
        pair => new Vector(pair.Value.Coordinates)).AsReadOnly();

    internal TickResult(long number, BattleOutcome outcome, List<OrderOutcome> outcomes,
        List<(Guid Projectile, Guid Target)> hits, CollisionReport? collisions = null)
    {
        Collisions = collisions;
        Number = number;
        Outcome = outcome;
        Orders = outcomes.AsReadOnly();
        Hits = hits.AsReadOnly();
        _positions = PositionSnapshot.Capture();
    }
}

internal sealed class BattleTick
{
    private readonly Queue<LocalOrder> _pending = new();
    private readonly List<ICommand> _events = [];
    internal readonly Queue<ICommand> Queue = new();
    private int _capacity = int.MaxValue;
    private int _reserved;
    // null means no unclaimed replies. Skip and Stop claim the step even when they cost zero.
    private int? _replySlots;
    private Action<int> _observe = _ => { };

    internal void Limit(int capacity, Action<int> observe)
    {
        _capacity = capacity;
        _observe = observe;
    }

    private int Depth => Queue.Count + _events.Count + _pending.Count + _reserved + _replySlots.GetValueOrDefault();

    // Skip uses only a participant seat. Stop cancels an existing repeat, even at capacity.
    internal bool TryReserve(PlayerOrder? order, Func<bool> reserveReady)
    {
        var cost = order is null or { Action: "Stop" } ? 0 : 1;
        if (_running || Depth + cost > _capacity || !reserveReady()) return false;
        _replySlots = _replySlots.GetValueOrDefault() + cost;
        _observe(Depth);
        return true;
    }

    internal void ClaimAnswers() => _replySlots = null;

    internal void RequireSpace(int count)
    {
        if (count > _capacity - Depth) throw new OrderRejectedException("Game command queue is full.");
        _observe(Depth + count);
    }

    private readonly HashSet<object> _moved = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<object, ICommand> _continuedMoves = new(ReferenceEqualityComparer.Instance);
    private ContactFrame? _frame;
    private IEnumerator<Action>? _commands;
    private ICommand _execution = null!;
    private bool _running;
    internal bool Stopped { get; private set; }
    private BattleChange? _readyChange;
    private readonly Dictionary<object, Guid> _readyIds = new(ReferenceEqualityComparer.Instance);
    private bool _hitReported;
    private List<(Guid Projectile, Guid Target)> _hits = [];
    internal Action<TickResult> Publishing { get; set; } = _ => { };
    private BattleOutcome _outcome;
    public TickResult Published { get; private set; } = null!;
    internal ActionJournal Journal { get; }
    internal long Time { get; private set; }
    internal List<ICommand> BeforeRepeats { get; } = [];
    internal List<ICommand> AfterRepeats { get; } = [];
    internal List<ICommand> AfterContacts { get; } = [];

    internal BattleTick() => Journal = new ActionJournal(() => Stopped = true);

    internal void Initialize()
    {
        _execution = Ioc.Resolve<ICommand>("Battle.Execution", (Action)(() => _commands!.Current()));
        ContactReactions.Current.Validate(PreparedCollisions.Current);
        if (PreparedCollisions.Current is { } geometry)
            foreach (var item in RegisterIoCDependencyGameRegistry.Registry().Values)
                geometry.Validate(item);
        Ioc.Resolve<ICommand>("Battle.ObserveFleets").Execute();
        var participants = Ioc.Resolve<IReadOnlyDictionary<string, string>>("Battle.Participants");
        var roster = new Dictionary<string, string>(participants, StringComparer.Ordinal).AsReadOnly();
        LocalGameComposition.Register("Battle.Roster", _ => roster);
        Publish(new TickResult(0, BattleOutcome.InProgress, [], []));
    }

    private void Publish(TickResult next)
    {
        Publishing(next);
        Published = next;
    }

    internal void ObjectAppearing(Guid id, IDictionary<string, object> item)
    {
        Journal.Record(() =>
        {
            RegisterIoCDependencyGameRegistry.Registry().Remove(id);
            item.Remove(AddObjectToRegistryCommand.Binding);
        });
        _frame?.Include(id, item, Journal);
    }

    public bool CanRepeat(object target, string action) => !IsMovement(action) || !_moved.Contains(target);

    internal void SkipCancelledRepeat() => _readyChange = null;

    internal void ExecuteAction(IDictionary<string, object>? moving, Action action) =>
        Journal.Execute(() =>
        {
            if (moving == null)
            {
                action();
                return;
            }
            Journal.Record(Ioc.Resolve<Action>("Battle.Movement.Capture", moving));
            var geometry = PreparedCollisions.Current;
            var start = geometry == null ? null : new Vector(PositionSnapshot.Read(moving)!.Coordinates);
            action();
            geometry?.Validate(moving, start);
        });

    internal void RecordRepeat(object target, string action, ICommand shell, bool executed)
    {
        if (_commands is null) return;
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

    internal void CheckActive()
    {
        if (Stopped)
            throw new InvalidOperationException("The battle is stopped.");
        if (_commands is not null) throw new InvalidOperationException("Tick already in progress.");
    }

    internal void Schedule(ICommand action)
    {
        // A signal during a suspended tick belongs to the next batch.
        if (_running || Stopped) CheckActive();
        RequireSpace(1);
        _events.Add(action);
    }

    internal void ExecuteImmediate(LocalOrder order)
    {
        CheckActive();
        var command = LocalGames.Build(order);
        var target = IsMovement(order.Action) ? RegisterIoCDependencyGameRegistry.Registry()[order.ObjectId] : null;
        Exception? failure;
        try { failure = ExecuteStep(command, target); }
        catch { Stopped = true; throw; }
        if (failure is OrderRejectedException rejection) throw rejection;
    }

    private Exception? ExecuteStep(ICommand command, IDictionary<string, object>? moving) =>
        Game.ExecuteCommand(command, () => ExecuteAction(moving, command.Execute));

    // Only the owner may resume a tick. No IoC scope or transaction spans a yield.
    internal TickResult? Advance(LocalOrder[]? orders, bool single)
    {
        if (orders is not null)
        {
            CheckActive();
            if (_replySlots.HasValue) throw new InvalidOperationException("The step has unclaimed replies.");
            // TakeReady released the reply slots. Count each incoming order once.
            RequireSpace(orders.Count(o => o.Action != "Stop"));
        }
        if (_running) throw new InvalidOperationException("Tick already in progress.");
        _running = true;
        try
        {
            if (orders is not null)
            {
                _commands = Phases(orders);
                // Even an empty turn has a contact command.
                _commands.MoveNext();
            }
            do
            {
                _execution.Execute();
                if (!_commands!.MoveNext())
                {
                    EndTick();
                    return Published;
                }
            } while (!single);
            return null;
        }
        catch
        {
            Stopped = true;
            EndTick();
            throw;
        }
        finally { _running = false; }
    }

    private void EndTick()
    {
        _commands!.Dispose();
        _commands = null;
        _reserved = 0;
        _moved.Clear();
        _readyIds.Clear();
        _continuedMoves.Clear();
        _frame = null;
        Time = Published.Number;
    }

    private IEnumerator<Action> Phases(LocalOrder[] incoming)
    {
        Time = Published.Number + 1;
        _hits = [];
        var queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
        var ready = queue.Count;
        var registry = RegisterIoCDependencyGameRegistry.Registry();
        foreach (var pair in registry) _readyIds[pair.Value] = pair.Key;
        Ioc.Resolve<ICommand>("Battle.Snapshot").Execute();
        var initial = Ioc.Resolve<Dictionary<Guid, Vector>>("Collision.Snapshot");
        var outcomes = new List<OrderOutcome>();
        var batch = _pending.Concat(incoming).ToArray();
        var events = _events.ToArray();
        _reserved = batch.Count(o => o.Action != "Stop") + events.Length;
        _events.Clear();
        _frame = new ContactFrame(initial, batch.Length + events.Length + BeforeRepeats.Count + ready + AfterRepeats.Count);
        _pending.Clear();
        foreach (var order in batch)
            yield return () =>
            {
                if (order.Action != "Stop") _reserved--;
                _frame.NextStep();
                outcomes.Add(ExecuteOrder(order, registry));
            };

        void Scheduled(ICommand command)
        {
            _frame.NextStep();
            ExecuteStep(command, null);
        }

        if (!_outcome.IsFinished)
        {
            foreach (var command in events)
                yield return () => { _reserved--; Scheduled(command); };
            foreach (var command in BeforeRepeats)
                yield return () => Scheduled(command);
        }

        for (var i = 0; i < ready && !_outcome.IsFinished; i++)
            yield return () =>
            {
                _frame.NextStep();
                var command = queue.Dequeue();
                _readyChange = new BattleChange(BattleChangeKind.Ready);
                if (Game.ExecuteCommand(command) is null && _readyChange is { } change)
                    CheckOutcome(change);
            };

        if (!_outcome.IsFinished)
        {
            foreach (var command in AfterRepeats)
                yield return () => Scheduled(command);
            yield return () =>
            {
                _hitReported = false;
                Ioc.Resolve<ICommand>("Battle.Contacts", initial, _frame).Execute();
            };
            if (!_outcome.IsFinished)
                foreach (var cleanup in AfterContacts) yield return () => ExecuteStep(cleanup, null);
            if (!_hitReported) CheckOutcome(new BattleChange(BattleChangeKind.Contacts));
        }

        if (_outcome.IsFinished)
        {
            for (var i = 0; i < outcomes.Count; i++)
                if (outcomes[i].Status == OrderStatus.Deferred)
                    outcomes[i] = outcomes[i] with { Status = OrderStatus.Rejected, Error = FinishedError() };
        }
        Publish(new TickResult(Time, _outcome, outcomes, _hits, _frame.Report));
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
            new(order.ObjectId, order.Participant, order.Action, status, error) { Receipt = order.Receipt };

        if (_outcome.IsFinished)
            return Report(OrderStatus.Rejected, FinishedError());

        ICommand command;
        try
        {
            // Recheck all addressed objects when a received order actually reaches its turn.
            if (order.Receipt != null) LocalGameComposition.CheckOrder(order);
            command = LocalGames.Build(order);
        }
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

    internal bool CommitContacts(List<(Guid Projectile, Guid Target)> hits, List<FrameContact> reactions)
    {
        _hits.AddRange(hits);
        _hitReported = true;
        CheckOutcome(hits.Count == 1 && reactions.Count == 0
            ? new BattleChange(BattleChangeKind.Hit, hits[0].Projectile, "Hit", OtherId: hits[0].Target)
            : new BattleChange(BattleChangeKind.Contacts) { Hits = hits.AsReadOnly(), Reactions = reactions.AsReadOnly() });
        return _outcome.IsFinished;
    }

    private void CheckOutcome(BattleChange change) => _outcome = Ioc.Resolve<BattleOutcome>("Battle.Evaluate", change);
}
