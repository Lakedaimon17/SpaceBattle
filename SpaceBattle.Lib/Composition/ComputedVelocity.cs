namespace SpaceBattle.Lib;

public static class ComputedVelocity
{
    public static void Register() =>
        PropertyBindings.Getter<IMovingObject, Vector>(nameof(IMovingObject.Velocity), item => Read(item, requireSpeed: true));

    internal static Vector Read(IDictionary<string, object> target, bool requireSpeed = false)
    {
        if (!target.TryGetValue("Type", out var type) || !Equals(type, "Ship") ||
            (!requireSpeed && !target.ContainsKey("Speed")))
            return (Vector)PropertyBindings.Stored(target, "Velocity", typeof(Vector));

        var angle = (Angle)PropertyBindings.Stored(target, "Angle", typeof(Angle));
        var speed = (int)PropertyBindings.Stored(target, "Speed", typeof(int));
        return Components(angle, speed);
    }

    internal static Vector Components(Angle angle, int speed)
    {
        var (sin, cos) = Math.SinCos(angle);
        // On these exact grid directions the component is ±1/2. Avoid perturbing nearby angles.
        var twelfths = 12.0 * angle.Numerator / angle.GridSize;
        if (twelfths is 1 or 5 or 7 or 11) sin = Math.CopySign(0.5, sin);
        if (twelfths is 2 or 4 or 8 or 10) cos = Math.CopySign(0.5, cos);
        int Component(double direction) => checked((int)Math.Round(speed * direction, MidpointRounding.AwayFromZero));
        return new Vector(Component(cos), Component(sin));
    }
}
