using SpaceBattle.Lib.Command;

namespace SpaceBattle.Lib;

public static class Meteorites
{
    public static void Register(long firstTick, long period, int limit, Vector origin, Vector velocity,
        Func<Vector, bool> outside, double radius = .5)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(firstTick);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(period);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        ArgumentNullException.ThrowIfNull(outside);
        if (!double.IsFinite(radius) || radius <= 0) throw new ArgumentOutOfRangeException(nameof(radius));
        if (origin.Dimension != 2 || velocity.Dimension != 2)
            throw new ArgumentException("Expected a two-dimensional meteor path.");

        var start = new Vector(origin.Coordinates);
        var step = new Vector(velocity.Coordinates);
        LocalGameComposition.Register("Meteorites.Create", _ => new Dictionary<string, object>
        {
            ["Type"] = "Meteorite", ["Owner"] = Guid.Empty,
            ["Position"] = new Vector(start.Coordinates), ["Velocity"] = new Vector(step.Coordinates),
            ["Radius"] = radius
        });
        Ioc.Resolve<Action<ICommand>>("Battle.BeforeRepeats")(new Callback(() =>
        {
            var time = Ioc.Resolve<long>("Battle.Time");
            if (time < firstTick || (time - firstTick) % period != 0 || Active().Count() >= limit) return;
            var meteor = Ioc.Resolve<IDictionary<string, object>>("Meteorites.Create");
            var launch = Ioc.Resolve<ICommand>("Actions.Start", meteor, "Move");
            Ioc.Resolve<ICommand>("Game.Registry.Add", Guid.NewGuid(), meteor).Execute();
            launch.Execute();
        }));
        ContactReactions.Current.Fallback("Meteorite", "Ship", ContactReactions.DestroyPair);
        Ioc.Resolve<Action<ICommand>>("Battle.AfterContacts")(new Callback(() =>
        {
            foreach (var (id, meteor) in Active().ToArray())
                if (outside(PositionSnapshot.Read(meteor)!))
                    Ioc.Resolve<ICommand>("Game.Registry.Delete", id).Execute();
        }));
    }

    private static IEnumerable<KeyValuePair<Guid, IDictionary<string, object>>> Active() =>
        RegisterIoCDependencyGameRegistry.Registry().Where(pair =>
            pair.Value.TryGetValue("Type", out var type) && Equals(type, "Meteorite"));
}
