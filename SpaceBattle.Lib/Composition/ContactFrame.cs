namespace SpaceBattle.Lib;

public sealed class ContactFrame
{
    private readonly IReadOnlyDictionary<Guid, Vector> _initial;
    private readonly Dictionary<(Guid Object, Guid Other), Vector> _atAppearance = new();

    private readonly Dictionary<Guid, int> _appeared = new();
    private readonly int _steps;
    private int _step;
    internal CollisionReport? Report { get; set; }

    internal ContactFrame(IReadOnlyDictionary<Guid, Vector> initial, int steps = 1)
    {
        _initial = initial;
        _steps = Math.Max(steps, 1);
    }

    internal void NextStep() => _step++;

    internal int FrameTime(Guid a, Guid b, double fraction)
    {
        int start = Math.Max(_appeared.GetValueOrDefault(a), _appeared.GetValueOrDefault(b));
        decimal micros = (start + (_steps - start) * (decimal)fraction) * 1_000_000 / _steps;
        return (int)Math.Round(micros, MidpointRounding.AwayFromZero);
    }

    internal void Include(Guid id, IDictionary<string, object> item, ActionJournal journal)
    {
        if (PositionSnapshot.Read(item) is not { } value) return;
        var origin = new Vector(value.Coordinates);
        int previousStep = _appeared.GetValueOrDefault(id);
        journal.Record(() => _appeared[id] = previousStep);
        _appeared[id] = _step;
        Set((id, id), origin);
        foreach (var other in RegisterIoCDependencyGameRegistry.Registry())
        {
            if (PositionSnapshot.Read(other.Value) is not { } position) continue;
            Set((id, other.Key), origin);
            Set((other.Key, id), new Vector(position.Coordinates));
        }

        void Set((Guid, Guid) pair, Vector position)
        {
            var previous = _atAppearance.GetValueOrDefault(pair);
            journal.Record(() =>
            {
                if (previous == null) _atAppearance.Remove(pair);
                else _atAppearance[pair] = previous;
            });
            _atAppearance[pair] = position;
        }
    }

    public Vector Start(Guid id, Guid other) =>
        _atAppearance.TryGetValue((id, other), out var start) ? start : _initial[id];
}
