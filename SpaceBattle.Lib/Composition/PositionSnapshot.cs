namespace SpaceBattle.Lib;

public sealed class PositionSnapshot
{
    public Dictionary<Guid, Vector> Positions { get; internal set; } = new();

    internal static Vector? Stored(IDictionary<string, object> item) =>
        item.TryGetValue("Position", out var value) ? (Vector)value : null;

    internal static Vector? Read(IDictionary<string, object> item) =>
        Ioc.Resolve<Vector?>("Battle.Position.Read", item);

    internal static Dictionary<Guid, Vector> Capture()
    {
        var result = new Dictionary<Guid, Vector>();
        foreach (var (id, item) in RegisterIoCDependencyGameRegistry.Registry())
            if (Read(item) is { } position)
                result[id] = new Vector(position.Coordinates);
        return result;
    }

    internal static Action CaptureMovement(IMovingObject moving)
    {
        var previous = new Vector(moving.Position.Coordinates);
        return () =>
        {
            if (moving.Position != previous) moving.Position = previous;
        };
    }

    internal static void RegisterReader() =>
        LocalGameComposition.Register("Battle.Position.Read", args => Stored((IDictionary<string, object>)args[0])!);

    public void Register()
    {
        RegisterReader();
        RegisterState();
    }

    internal void RegisterState()
    {
        Ioc.Resolve<App.ICommand>("IoC.Register", "Collision.Snapshot.State", (object[] _) => this).Execute();
        Ioc.Resolve<App.ICommand>("IoC.Register", "Collision.Snapshot", (object[] _) => Positions).Execute();
    }
}
