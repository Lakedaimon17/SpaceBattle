namespace SpaceBattle.Lib.Command;

public sealed class BurnFuelCommand(IFuelBurnable target, int cost) : ICommand
{
    public void Execute() => target.Fuel = FuelBalance.Remaining(target.Fuel, cost);
}
