namespace SpaceBattle.Lib;

internal readonly record struct Bounds(double Left, double Right, double Bottom, double Top)
{
    internal static Bounds Of(IEnumerable<Disc> discs)
    {
        double left = double.PositiveInfinity, right = double.NegativeInfinity, bottom = left, top = right;
        foreach (var disc in discs)
        {
            left = Math.Min(left, disc.X - disc.Radius);
            right = Math.Max(right, disc.X + disc.Radius);
            bottom = Math.Min(bottom, disc.Y - disc.Radius);
            top = Math.Max(top, disc.Y + disc.Radius);
        }
        return new(left, right, bottom, top);
    }

    internal Bounds Sweep(Vector start, Vector end)
    {
        var a = start.Coordinates;
        var b = end.Coordinates;
        // Round outward so a rotated disc tangent to a cell boundary occupies that cell.
        const double margin = 1e-7;
        return new(Math.BitDecrement(Math.Min(a[0], b[0]) + Left - margin),
            Math.BitIncrement(Math.Max(a[0], b[0]) + Right + margin),
            Math.BitDecrement(Math.Min(a[1], b[1]) + Bottom - margin),
            Math.BitIncrement(Math.Max(a[1], b[1]) + Top + margin));
    }

    internal bool Overlaps(Bounds other) => Left <= other.Right && Right >= other.Left &&
        Bottom <= other.Top && Top >= other.Bottom;
}

// Each sweep is built from a complete frame. No cell survives into another tick.
internal sealed class SweptGrid
{
    private readonly Dictionary<(long X, long Y), List<Guid>> _cells = new();
    private readonly Dictionary<Guid, Bounds> _bounds = new();
    private readonly List<Guid> _large = [];
    private readonly double _size;
    internal readonly HashSet<(Guid A, Guid B)> Pairs = [];
    internal int CellCount => _cells.Count;

    internal SweptGrid(double size)
    {
        if (!(size > 0 && double.IsFinite(size))) throw new ArgumentOutOfRangeException(nameof(size));
        _size = size;
    }

    internal void Add(Guid id, Bounds box)
    {
        void Consider(Guid other)
        {
            if (_bounds[other].Overlaps(box))
                Pairs.Add(id.CompareTo(other) < 0 ? (id, other) : (other, id));
        }

        long Cell(double value) => checked((long)Math.Floor(value / _size));
        long left = Cell(box.Left), right = Cell(box.Right), bottom = Cell(box.Bottom), top = Cell(box.Top);
        // Unbounded legacy trajectories may span billions of cells. Compare oversized
        // boxes with all prior objects, then include them for every subsequent insertion.
        if (((double)right - left + 1) * ((double)top - bottom + 1) > 65_536)
        {
            foreach (var previous in _bounds.Keys) Consider(previous);
            _large.Add(id);
        }
        else
        {
            foreach (var previous in _large) Consider(previous);
            for (long x = left; x <= right; x++)
            for (long y = bottom; y <= top; y++)
            {
                if (!_cells.TryGetValue((x, y), out var occupants))
                    _cells[(x, y)] = occupants = [];
                foreach (var other in occupants) Consider(other);
                occupants.Add(id);
            }
        }
        _bounds.Add(id, box);
    }
}
