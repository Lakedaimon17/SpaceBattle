using SpaceBattle.Lib.Command;

namespace SpaceBattle.Lib;

// One accumulator per frame. Only successful groups contribute to the next tick.
internal sealed class VelocityChanges(ActionJournal journal)
{
    private sealed class Body(IDictionary<string, object> item, double weight, Vector velocity)
    {
        internal readonly IDictionary<string, object> Item = item;
        internal readonly double Weight = weight;
        internal readonly int X = velocity.Coordinates[0], Y = velocity.Coordinates[1];
        internal (double X, double Y) Delta;
    }

    private readonly Dictionary<Guid, Body> _bodies = [];
    private readonly SortedSet<Guid> _changed = [];

    private Body Read(Guid id, IDictionary<string, object> item)
    {
        if (_bodies.TryGetValue(id, out var existing)) return existing;
        var weight = item.TryGetValue("InverseMass", out var value) ? (double)value : 1;
        if (!(weight >= 0 && double.IsFinite(weight))) throw new ArgumentOutOfRangeException("InverseMass");
        var velocity = weight == 0 ? new Vector(0, 0) : Ioc.Resolve<IMovingObject>("Adapters.IMovingObject", item).Velocity;
        if (velocity.Dimension != 2) throw new InvalidOperationException("Bounce requires two velocity components.");
        return _bodies[id] = new Body(item, weight, velocity);
    }

    internal void Bounce(ContactContext context, double restitution)
    {
        var contact = context.Contact;
        if (contact.Normal is not { } n) return;
        var a = Read(contact.First, context.First);
        var b = Read(contact.Second, context.Second);
        // The encoded normal is quantized. Divide by its squared length to project exactly.
        double approach = ((double)b.X - a.X) * n.X + ((double)b.Y - a.Y) * n.Y;
        if (approach >= 0) return;
        double impulse = -(1 + restitution) * approach / (n.X * n.X + n.Y * n.Y);
        double scale = Math.Max(a.Weight, b.Weight);
        double sum = a.Weight / scale + b.Weight / scale;
        Add(contact.First, a, -impulse);
        Add(contact.Second, b, impulse);

        void Add(Guid id, Body body, double signed)
        {
            if (body.Weight == 0) return;
            var old = body.Delta;
            journal.Record(() => body.Delta = old);
            double change = signed * (body.Weight / scale) / sum;
            body.Delta = (old.X + change * n.X, old.Y + change * n.Y);
            _changed.Add(id);
        }
    }

    internal void BeginGroup() => _changed.Clear();

    internal List<ICommand> PrepareWrites(Func<Guid, bool> live)
    {
        var writes = new List<ICommand>();
        foreach (var id in _changed)
        {
            if (!live(id)) continue;
            var body = _bodies[id];
            int Component(double value) => checked((int)Math.Round(value, MidpointRounding.AwayFromZero));
            var next = new Vector(Component(body.X + body.Delta.X), Component(body.Y + body.Delta.Y));
            var bound = PreparedCollisions.Current!.Profile.MaxMove;
            if (next.Coordinates.Any(c => Math.Abs((long)c) > bound))
                throw new InvalidOperationException("Bounce exceeds the movement profile.");
            writes.Add(Ioc.Resolve<ICommand>("Battle.Velocity.Prepare", body.Item, next));
        }
        return writes;
    }

    internal static ICommand Prepare(IDictionary<string, object> item, Vector next)
    {
        if (!Equals(item["Type"], "Ship") || !item.ContainsKey("Speed"))
            return new Callback(() => PropertyBindings.Store(item, "Velocity", next));

        int x = next.Coordinates[0], y = next.Coordinates[1];
        var course = (Angle)item["Angle"];
        int speed = (int)Math.Round(Math.Sqrt((double)x * x + (double)y * y), MidpointRounding.AwayFromZero);
        int k = (int)Math.Round(Math.Atan2(y, x) * course.GridSize / (2 * Math.PI), MidpointRounding.AwayFromZero);
        var angle = speed == 0 ? course : new Angle(k, course.GridSize);
        if (ComputedVelocity.Components(angle, speed) != next)
            throw new InvalidOperationException("Bounce cannot be represented on this angle grid.");
        return new Callback(() =>
        {
            PropertyBindings.Store(item, "Angle", angle);
            PropertyBindings.Store(item, "Speed", speed);
        });
    }
}
