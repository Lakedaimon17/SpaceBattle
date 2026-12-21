namespace SpaceBattle.Lib.Command;

public sealed class CheckFuelCommand(IFuelCheckable target, int cost) : ICommand
{
    public void Execute() => FuelBalance.Remaining(target.Fuel, cost);
}

internal static class FuelBalance
{
    internal static int Remaining(int available, int cost)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(cost);
        if (available < cost) throw new OrderRejectedException("Insufficient fuel for this step.",
            OrderFailure.InsufficientFuel);
        return available - cost;
    }
}
