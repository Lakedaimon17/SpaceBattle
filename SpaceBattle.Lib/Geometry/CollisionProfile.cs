namespace SpaceBattle.Lib;

public readonly record struct Disc(double X, double Y, double Radius);
public readonly record struct CollisionPath(int Shape, Angle? Angle, Vector Start, Vector End);
public readonly record struct Contact(double Time, (double X, double Y)? Normal)
{
    internal Contact Reverse() => new(Time, Normal is { } n ? (-n.X, -n.Y) : null);
}

public sealed class CollisionShape
{
    public int Version { get; }
    public int Orientations { get; }
    internal readonly Disc[] Parts;

    public CollisionShape(int version, int orientations, params Disc[] parts)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(orientations);
        if (parts.Length == 0 || parts.Any(p => !(Math.Abs(p.X) <= 100_000_000 &&
            Math.Abs(p.Y) <= 100_000_000 && p.Radius is > 0 and <= 100_000_000)))
            throw new ArgumentException("Expected finite local discs within the format limits.");
        Version = version;
        Orientations = orientations;
        Parts = [.. parts];
    }

    internal Disc[] Rotate(int k)
    {
        var (sin, cos) = double.SinCosPi(2.0 * k / Orientations);
        return Parts.Select(p => new Disc(p.X * cos - p.Y * sin, p.X * sin + p.Y * cos, p.Radius)).ToArray();
    }
}

public sealed class CollisionProfile
{
    public int Id { get; }
    public int MaxMove { get; }
    public int VariantCount => Variants.Length;
    internal readonly CollisionShape[] Shapes;
    internal readonly Disc[][] Variants;
    internal readonly int[] Offsets;
    internal readonly long MetadataBudget;

    public static CollisionProfile First() => new(1, 4,
        new CollisionShape(1, 1, new Disc(0, 0, .25)),
        new CollisionShape(1, 1, new Disc(0, 0, 1)),
        new CollisionShape(1, 8, new Disc(0, 0, .5), new Disc(1, 0, .25), new Disc(0, -1, .25)));

    public CollisionProfile(int id, int maxMove, params CollisionShape[] shapes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(id);
        ArgumentOutOfRangeException.ThrowIfNegative(maxMove);
        // Even a single self-pair requires (4m+1)^4 records.
        if (maxMove > 15 || shapes.Length == 0)
            throw new ArgumentException("Expected a nonempty profile within the index budget.");
        Id = id;
        MaxMove = maxMove;
        var count = shapes.Sum(s => (long)s.Orientations);
        // Reserve array headers, shape descriptors, the square block directory and all discs.
        if (count > 2048) throw new ArgumentException("Too many variants.");
        MetadataBudget = 4096 + 512 * count + 32 * count * count +
            24 * shapes.Sum(s => (1L + s.Orientations) * s.Parts.Length);
        if (MetadataBudget > CollisionTable.MemoryLimit) throw new ArgumentException("Catalog exceeds budget.");
        Shapes = [.. shapes];
        Offsets = new int[shapes.Length];
        Variants = new Disc[count][];
        int index = 0;
        for (int i = 0; i < shapes.Length; i++)
        {
            Offsets[i] = index;
            for (int k = 0; k < shapes[i].Orientations; k++)
                Variants[index++] = shapes[i].Rotate(k);
        }
    }

    internal int Variant(int shape, Angle? course)
    {
        if ((uint)shape >= Shapes.Length) throw new OrderRejectedException("Unknown shape.");
        int n = Shapes[shape].Orientations;
        if (n == 1) return Offsets[shape];
        if (course?.GridSize != n) throw new OrderRejectedException("Unsupported orientation grid.");
        return Offsets[shape] + course.Numerator;
    }

    internal int Validate(CollisionPath path, bool limit)
    {
        if (path.Start.Dimension != 2 || path.End.Dimension != 2)
            throw new OrderRejectedException("Collision paths must be two-dimensional.");
        if (limit && (Math.Abs((long)path.End.Coordinates[0] - path.Start.Coordinates[0]) > MaxMove ||
                      Math.Abs((long)path.End.Coordinates[1] - path.Start.Coordinates[1]) > MaxMove))
            throw new OrderRejectedException("Movement exceeds collision profile.");
        return Variant(path.Shape, path.Angle);
    }

    public Contact? Reference(CollisionPath a, CollisionPath b)
    {
        var key = PairKey.Create(this, a, b, false);
        var hit = ContactSolver.Sweep(Variants[key.A], Variants[key.B], key.X, key.Y, key.Vx, key.Vy);
        return key.Reversed ? hit?.Reverse() : hit;
    }
}

internal readonly record struct PairKey(int A, int B, long X, long Y, long Vx, long Vy, bool Reversed)
{
    internal static PairKey Create(CollisionProfile profile, CollisionPath a, CollisionPath b, bool limit)
    {
        int i = profile.Validate(a, limit), j = profile.Validate(b, limit);
        long x = (long)b.Start.Coordinates[0] - a.Start.Coordinates[0];
        long y = (long)b.Start.Coordinates[1] - a.Start.Coordinates[1];
        long vx = (long)b.End.Coordinates[0] - a.End.Coordinates[0] - x;
        long vy = (long)b.End.Coordinates[1] - a.End.Coordinates[1] - y;
        // For equal variants use the same component tie-breaker in both argument orders.
        if (i > j || (i == j && (x, y, vx, vy).CompareTo(default) < 0))
            return new(j, i, -x, -y, -vx, -vy, true);
        return new(i, j, x, y, vx, vy, false);
    }
}
