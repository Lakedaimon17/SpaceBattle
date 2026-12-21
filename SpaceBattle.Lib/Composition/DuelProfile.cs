using SpaceBattle.Lib.Command;
using SpaceBattle.Lib.Interfaces;
using static SpaceBattle.Lib.LocalGameComposition;
using static SpaceBattle.Lib.RegisterIoCDependencyGameRegistry;

namespace SpaceBattle.Lib;

internal static class DuelProfile
{
    internal static void RegisterCommon()
    {
        Register("Battle.ObserveFleets", _ => new Callback(ObserveFleets));
        Register("Battle.Snapshot", _ => new SnapshotPositionsCommand());
        Register("Battle.Geometry", _ => null!);
        Register("Battle.CellSize", _ => 2.0);
        Register("Battle.Velocity.Prepare", args =>
            VelocityChanges.Prepare((IDictionary<string, object>)args[0], (Vector)args[1]));
        MacroSpecifications.RegisterCommon();
        Register("Battle.IsMovement", args => Equals(args[0], "Move"));
        Register("Commands.Start", args => Ioc.Resolve<ICommand>("Actions.Start", args));
        Register("Commands.Stop", args => Ioc.Resolve<ICommand>("Actions.Stop", args));
        Register("Battle.Contacts", args => new Callback(() => Contacts((ContactFrame)args[1])));
        Register("Actions.Capture", args => ((CommandInjectableCommand)args[0]).Capture());
        Register("Battle.Hit", args => new DestroyObjectsCommand((Guid)args[0], (Guid)args[1]));
        Register("Battle.Survival.TargetType", _ => "Ship");
        Register("Battle.Participants", _ => InferParticipants());
        Register("Battle.Victory", _ => (Func<string?>)Winner);
        Register("Battle.Outcome", _ => (Func<BattleOutcome>)Outcome);
        Register("Battle.Evaluate", _ => Ioc.Resolve<Func<BattleOutcome>>("Battle.Outcome")());
        Register("Game.Receiver", _ => Ioc.Resolve<ICommandReceiver>("Game.Queue.Receiver"));
        Register("Actions.StepReady", args => Ioc.Resolve<BattleTick>("Battle.Tick").CanRepeat(args[0], (string)args[1]));
    }

    internal static void RegisterState()
    {
        var tick = new BattleTick();
        Register("Battle.Tick", _ => tick);
        var fleets = new HashSet<string>();
        Register("Battle.Fleets", _ => fleets);
    }

    internal static void ObserveFleets() => Fleets().UnionWith(SurvivalAssets().Select(FleetOf));

    private static HashSet<string> Fleets() => Ioc.Resolve<HashSet<string>>("Battle.Fleets");

    private static IEnumerable<KeyValuePair<Guid, IDictionary<string, object>>> Ships() =>
        Registry().Where(pair => Equals(pair.Value.ObjectType(), "Ship"));

    internal static object? ObjectType(this IDictionary<string, object> item) =>
        item.TryGetValue("Type", out var type) ? type : null;

    internal static void ValidateAppearance(IDictionary<string, object> item)
    {
        if (PreparedCollisions.Current is { } geometry)
            geometry.Validate(item);
        else if (item.ObjectType() is "Projectile" &&
                 Ships().Any(ship => PositionSnapshot.Read(ship.Value)?.Dimension != 2))
            throw new OrderRejectedException("The duel requires two-dimensional targets.");
    }

    private static IEnumerable<IDictionary<string, object>> SurvivalAssets()
    {
        var type = Ioc.Resolve<string>("Battle.Survival.TargetType");
        return Registry().Values.Where(item => Equals(item.ObjectType(), type));
    }

    private static string FleetOf(IDictionary<string, object> item) =>
        (string)(item.TryGetValue("Fleet", out var fleet) ? fleet : OwnerOf(item));

    internal static string OwnerOf(IDictionary<string, object> item) =>
        item.TryGetValue("Owner", out var owner) && !string.IsNullOrWhiteSpace(owner as string)
            ? (string)owner : throw new InvalidOperationException("Expected a nonempty owner.");

    private static Dictionary<string, string> InferParticipants()
    {
        var players = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in SurvivalAssets())
        {
            var fleet = FleetOf(item);
            var owner = OwnerOf(item);
            if (players.TryGetValue(fleet, out var previous) && previous != owner)
                throw new InvalidOperationException($"Fleet {fleet} needs an explicit participant.");
            players[fleet] = owner;
        }
        return players;
    }

    private static IReadOnlyDictionary<string, string> Participants() =>
        Ioc.Resolve<IReadOnlyDictionary<string, string>>("Battle.Roster");

    private static IEnumerable<string> SurvivingFleets(IReadOnlyDictionary<string, string> participants) =>
        SurvivalAssets().Select(FleetOf).Where(participants.ContainsKey).Distinct(StringComparer.Ordinal);

    private static string? Winner()
    {
        var participants = Participants();
        if (participants.Count < 2) return null;
        var alive = SurvivingFleets(participants).Take(2).ToArray();
        return alive.Length == 1 ? participants[alive[0]] : null;
    }

    private static BattleOutcome Outcome()
    {
        var winner = Ioc.Resolve<Func<string?>>("Battle.Victory")();
        if (winner is not null) return BattleOutcome.Victory(winner);

        var participants = Participants();
        return participants.Count >= 2 && !SurvivingFleets(participants).Any()
            ? BattleOutcome.Draw : BattleOutcome.InProgress;
    }

    internal static IDictionary<string, object> Projectile(IDictionary<string, object> ship)
    {
        var pose = RegisterIoCDependencyFireCommand.ReadPose(ship);
        double radians = pose.Angle;
        return new Dictionary<string, object>
        {
            ["Id"] = Guid.NewGuid(), ["Owner"] = ship["Owner"], ["Type"] = "Projectile",
            ["Position"] = new Vector(pose.Position.Coordinates), ["Radius"] = 0.25,
            ["Receiver"] = Ioc.Resolve<ICommandReceiver>("Game.Receiver"),
            ["Velocity"] = new Vector((int)Math.Round(2 * Math.Cos(radians)), (int)Math.Round(2 * Math.Sin(radians)))
        };
    }

    internal static object? ShipOwner(IDictionary<string, object> ship) =>
        ship.TryGetValue("Owner", out var player) ? player : Participants().GetValueOrDefault(FleetOf(ship));

    private static void Contacts(ContactFrame frame)
    {
        if (frame.Report != null) return;
        var rules = ContactReactions.Current;
        var geometry = PreparedCollisions.Current;
        var registry = Registry();
        var objects = registry.ToDictionary();
        var scene = new CollisionScene(frame, geometry, Ioc.Resolve<double>("Battle.CellSize"));
        // Unconfigured duels can contain non-spatial assets and ships without a collision shape.
        if (objects.Count > 1)
        {
            var shooters = objects.Values.Where(o => o.ObjectType() is "Projectile")
                .Select(o => o["Owner"]).ToHashSet();
            foreach (var (id, item) in objects)
                if (geometry != null || rules.HasPairs && item.ContainsKey("Radius") || item.ObjectType() is "Projectile" ||
                    item.ObjectType() is "Ship" && shooters.Any(owner => !Equals(owner, ShipOwner(item))))
                    scene.Add(id, item, PositionSnapshot.Read(item)!, Shape);
        }
        frame.Report = scene.Detect();
        var tick = Ioc.Resolve<BattleTick>("Battle.Tick");
        new ContactGroups(tick, rules, objects).Execute(frame.Report.Contacts);
    }

    private static Circle[] Shape(IDictionary<string, object> item) =>
        [new Circle(new Vector(0, 0), (double)item["Radius"])];
}
