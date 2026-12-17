using SpaceBattle.Lib.Command;

namespace SpaceBattle.Lib;

public readonly record struct FrameContact(Guid First, Guid Second, int Time, (double X, double Y)? Normal);
public sealed record CollisionReport(int OccupiedCells, int CandidateCount, IReadOnlyList<FrameContact> Contacts);

internal sealed class CollisionScene(ContactFrame frame, CollisionTable? table, double cellSize)
{
    private readonly SweptGrid _grid = new(cellSize);
    private readonly Dictionary<Guid, CollisionPath> _paths = new();
    private readonly Dictionary<Guid, IReadOnlyList<Circle>> _circles = new();

    internal void Add(Guid id, IDictionary<string, object> item, Vector position,
        Func<IDictionary<string, object>, IReadOnlyList<Circle>> legacyShape)
    {
        var start = frame.Start(id, id);
        var end = new Vector(position.Coordinates);
        Bounds bounds;
        if (table != null)
        {
            var path = table.Path(item, start, end);
            _paths[id] = path;
            bounds = table.Extent(path);
        }
        else
        {
            _paths[id] = new CollisionPath(0, null, start, end);
            var shape = _circles[id] = legacyShape(item);
            bounds = Bounds.Of(shape.Select(c => new Disc(c.Center.Coordinates[0], c.Center.Coordinates[1], c.Radius)));
        }
        _grid.Add(id, bounds.Sweep(start, end));
    }

    internal CollisionReport Detect()
    {
        var contacts = new List<FrameContact>();
        foreach (var (a, b) in _grid.Pairs)
        {
            var left = _paths[a] with { Start = frame.Start(a, b) };
            var right = _paths[b] with { Start = frame.Start(b, a) };
            if (table != null)
            {
                if (table.Query(left, right) is { } hit)
                    contacts.Add(new(a, b, frame.FrameTime(a, b, hit.Time), hit.Normal));
            }
            else if (CollisionDetector.FirstContact(left.Start, left.End, _circles[a],
                         right.Start, right.End, _circles[b]) is { } time)
                contacts.Add(new(a, b, frame.FrameTime(a, b, time), null));
        }
        var sorted = contacts.OrderBy(c => c.Time).ThenBy(c => c.First).ThenBy(c => c.Second).ToArray();
        return new(_grid.CellCount, _grid.Pairs.Count, Array.AsReadOnly(sorted));
    }
}
