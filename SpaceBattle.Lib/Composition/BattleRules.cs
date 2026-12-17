namespace SpaceBattle.Lib;

public static class BattleRules
{
    private const string Key = "Participation.Rule";

    internal static void RegisterDefaults()
    {
        Ioc.Resolve<App.ICommand>("IoC.Register", Key, (object[] args) =>
            RequiredDependency.Resolve<Func<RuleParameters, Action>>($"{Key}.{args[0]}")).Execute();

        // LocalGames already supplies the last surviving fleet condition.
        Register("Victory.LastFleet", _ => () => { });
        Register("ComputedVelocity", _ => ComputedVelocity.Register);
        Register("Ammunition", _ => Ammunition.Register);
        Register("FuelMovement", p =>
        {
            var cost = p.Integer("Cost", 0);
            return () => FuelMovement.Register(cost);
        });
        Register("Refueling", p =>
        {
            var distance = p.Number("MaxDistance", 0);
            var capacity = p.Integer("Capacity", 1);
            var amount = p.Integer("MaxAmount", 1);
            return () => Refueling.Register(distance, capacity, amount);
        });
        Register("Meteorites", p =>
        {
            var limit = p.Integer("Count", 1);
            return () => Meteorites.Register(2, 3, limit, new(-4, 4), new(1, 0), position => position.Coordinates[0] > 4);
        });
    }

    public static void Register(string name, Func<RuleParameters, Action> prepare)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(prepare);
        Ioc.Resolve<App.ICommand>("IoC.Register", $"{Key}.{name}", (object[] _) => prepare).Execute();
    }

    internal static (BattleConfiguration Configuration, Action Configure) Prepare(BattleConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var rules = new List<RuleDescriptor>();
        var installers = new List<Action>();
        foreach (var rule in configuration.Rules)
        {
            var prepare = Ioc.Resolve<Func<RuleParameters, Action>>(Key, rule.Name);
            var parameters = new RuleParameters(configuration, rule);
            installers.Add(prepare(parameters) ?? throw new InvalidOperationException("Missing rule installer."));
            rules.Add(parameters.Normalized());
        }

        return (new BattleConfiguration(configuration.FleetCount, rules), () =>
        {
            foreach (var install in installers) install();
        });
    }
}
