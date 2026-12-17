using System.Globalization;

namespace SpaceBattle.Lib;

public static class StartingFleets
{
    public static void Register(Action<BattleAssignment> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        Ioc.Resolve<App.ICommand>("IoC.Register", "Participation.CreateGame", (object[] _) => configure).Execute();
    }

    public static void Configure(BattleAssignment assignment)
    {
        var rules = assignment.Configuration.Rules;
        var computed = rules.Any(rule => rule.Name == "ComputedVelocity");
        var refueling = rules.FirstOrDefault(rule => rule.Name == "Refueling");
        var capacity = refueling is null ? 4 : int.Parse(refueling.Parameters["Capacity"], CultureInfo.InvariantCulture);
        var participants = assignment.Fleets.ToDictionary(f => f.FleetId, f => f.PlayerId).AsReadOnly();
        var permissions = new Dictionary<string, IDictionary<string, IEnumerable<string>>>();
        var empty = new Dictionary<string, IEnumerable<string>>().AsReadOnly();
        LocalGameComposition.Register("Battle.Participants", _ => participants);
        LocalGameComposition.Register("Authorization.GetPermissions", args =>
            permissions.GetValueOrDefault((string)args[0], empty));

        for (var index = 0; index < assignment.Fleets.Count; index++)
        {
            var fleet = assignment.Fleets[index];
            var rights = new Dictionary<string, IEnumerable<string>>();
            var position = new Vector(index * 8, 0);
            var direction = index == 0 ? 1 : -1;
            var fuel = capacity;
            if (fleet.TankerId is Guid tanker)
            {
                AddShip(tanker, fleet, new Vector(index * 8, 1), direction, computed, capacity);
                rights.Add(tanker.ToString(), Actions("Refuel", "Start.Refuel"));
                fuel = capacity / 2;
            }
            AddShip(fleet.ShipId, fleet, position, direction, computed, fuel);
            rights.Add(fleet.ShipId.ToString(), fleet.TankerId.HasValue ? Actions("ReceiveFuel") : Actions());
            permissions.Add(fleet.PlayerId, rights.AsReadOnly());
        }
    }

    private static IReadOnlyList<string> Actions(params string[] extra) =>
        Array.AsReadOnly<string>(["Move", "Rotate", "Fire", "Start.Move", "Start.Rotate", "Start.Fire", "Stop", .. extra]);

    private static void AddShip(Guid id, AssignedFleet fleet, Vector position, int direction, bool computed, int fuel)
    {
        var ship = new Dictionary<string, object>
        {
            ["Type"] = "Ship", ["Owner"] = fleet.PlayerId, ["Fleet"] = fleet.FleetId,
            ["Position"] = position, ["Radius"] = .25,
            ["Angle"] = new Angle(direction == 1 ? 0 : 4, 8), ["AngularVelocity"] = new Angle(1, 8),
            ["Fuel"] = fuel, ["Ammo"] = 3
        };
        if (computed) ship["Speed"] = 1;
        else ship["Velocity"] = new Vector(direction, 0);
        Ioc.Resolve<ICommand>("Game.Registry.Add", id, ship).Execute();
    }
}
