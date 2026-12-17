using SpaceBattle.Lib.Command;

namespace SpaceBattle.Lib;

public static class PreparedCollisions
{
    public static void Register(this CollisionTable table)
    {
        LocalGameComposition.Register("Battle.Geometry", _ => table);
        PropertyBindings.Setter<IRotatingObject, Angle>("Angle", (item, angle) => new Callback(() =>
        {
            ValidateOrientation(table.Profile, item, angle);
            PropertyBindings.Store(item, "Angle", angle);
        }));
    }

    internal static CollisionTable? Current => Ioc.Resolve<CollisionTable?>("Battle.Geometry");

    private static int ValidateOrientation(CollisionProfile profile, IDictionary<string, object> item, Angle? angle)
    {
        int shape;
        double? radius = null;
        if (item.TryGetValue("Shape", out var id))
            shape = id is int index ? index : throw new OrderRejectedException("Expected numeric shape.");
        else
        {
            // The first catalog has two centered circles. Custom catalogs can bind by index.
            if (!item.TryGetValue("Radius", out var value) || value is not double r)
                throw new OrderRejectedException("Missing collision shape.");
            shape = r == .25 ? 0 : 1;
            radius = r;
        }
        profile.Variant(shape, angle);
        if (radius.HasValue && (profile.Shapes[shape].Parts is not [var disc] || disc != new Disc(0, 0, radius.Value)))
            throw new OrderRejectedException("Unsupported circle.");
        if (item.TryGetValue("ShapeVersion", out var version) && !Equals(version, profile.Shapes[shape].Version))
            throw new OrderRejectedException("Unsupported shape version.");
        if (item.TryGetValue("AngularVelocity", out var velocity) &&
            (velocity is not Angle speed || speed.GridSize != angle?.GridSize))
            throw new OrderRejectedException("Incompatible rotation grid.");
        return shape;
    }

    internal static CollisionPath Path(this CollisionTable table, IDictionary<string, object> item,
        Vector start, Vector end)
    {
        Angle? course = null;
        if (item.TryGetValue("Angle", out var value))
            course = value as Angle ?? throw new OrderRejectedException("Expected a course angle.");
        return new(ValidateOrientation(table.Profile, item, course), course, start, end);
    }

    internal static void Validate(this CollisionTable table, IDictionary<string, object> item, Vector? start = null)
    {
        var end = PositionSnapshot.Read(item) ?? throw new OrderRejectedException("Missing position.");
        table.Profile.Validate(table.Path(item, start ?? end, end), true);
    }
}
