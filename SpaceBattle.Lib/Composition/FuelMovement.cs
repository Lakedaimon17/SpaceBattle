using SpaceBattle.Lib.Command;

namespace SpaceBattle.Lib;

public static class FuelMovement
{
    private sealed class FuelAdapter(IDictionary<string, object> target) : IFuelCheckable, IFuelBurnable
    {
        public int Fuel
        {
            get => (int)target["Fuel"];
            set => target["Fuel"] = value;
        }
    }

    private sealed class JournaledFuel(IFuelBurnable source, Action<Action> record) : IFuelBurnable
    {
        public int Fuel
        {
            get => source.Fuel;
            set
            {
                var previous = source.Fuel;
                record(() => source.Fuel = previous);
                source.Fuel = value;
            }
        }
    }

    internal static void RegisterDefaults()
    {
        static FuelAdapter Adapt(object[] args)
        {
            var target = (IDictionary<string, object>)args[0];
            if (!target.TryGetValue("Fuel", out var value) || value is not int)
                throw new ArgumentException("Expected an integer Fuel balance.");
            return new FuelAdapter(target);
        }

        CommandGenerator.RegisterTypedAdapter(typeof(IFuelCheckable), Adapt);
        CommandGenerator.RegisterTypedAdapter(typeof(IFuelBurnable), Adapt);
        LocalGameComposition.Register("Fuel.AppliesTo", args =>
            ((IDictionary<string, object>)args[0]).TryGetValue("Type", out var type) && Equals(type, "Ship"));
    }

    internal static IFuelBurnable Tank(object target)
    {
        var source = Ioc.Resolve<IFuelBurnable>("Adapters.IFuelBurnable", target);
        var record = Ioc.Resolve<Action<Action>>("Game.Action.RecordUndo");
        return new JournaledFuel(source, record);
    }

    public static void Register(int cost, params string[] checks)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cost);
        string[] steps = [.. checks, "Commands.CheckFuel", "Commands.Move", "Commands.BurnFuel"];
        LocalGameComposition.Register("Specs.Move", _ => steps.ToArray());
        LocalGameComposition.Register("Commands.CheckFuel", args =>
            new CheckFuelCommand(Ioc.Resolve<IFuelCheckable>("Adapters.IFuelCheckable", args[0]), cost));
        LocalGameComposition.Register("Commands.BurnFuel", args => new BurnFuelCommand(Tank(args[0]), cost));
        LocalGameComposition.Register("Game.Action.Key", args =>
            args[0] is "Move" ? "Fuel.Move" : $"Commands.{args[0]}");
        LocalGameComposition.Register("Fuel.Move", args =>
        {
            var key = Ioc.Resolve<bool>("Fuel.AppliesTo", args[0]) ? "Macro.Move" : "Commands.Move";
            return Ioc.Resolve<ICommand>(key, args);
        });
    }
}
