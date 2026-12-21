namespace SpaceBattle.Lib;

public sealed class ContactFrame
{
    private readonly IReadOnlyDictionary<Guid, Vector> _initial;
    private readonly Dictionary<(Guid Object, Guid Other), Vector> _atAppearance = new();

    internal ContactFrame(IReadOnlyDictionary<Guid, Vector> initial) => _initial = initial;

    internal void Include(Guid id, IDictionary<string, object> item)
    {
        if (PositionSnapshot.Read(item) is not { } value) return;
        var origin = new Vector(value.Coordinates);
        foreach (var other in RegisterIoCDependencyGameRegistry.Registry())
        {
            if (PositionSnapshot.Read(other.Value) is not { } position) continue;
            _atAppearance[(id, other.Key)] = origin;
            _atAppearance[(other.Key, id)] = new Vector(position.Coordinates);
        }
    }

    public Vector Start(Guid id, Guid other) =>
        _atAppearance.TryGetValue((id, other), out var start) ? start : _initial[id];
}
