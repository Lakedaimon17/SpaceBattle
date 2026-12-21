namespace SpaceBattle.Lib;

public static class Refueling
{
    private sealed class Transfer(IFuelBurnable source, IFuelBurnable recipient, int amount,
        int capacity, Func<bool> canTransfer) : ICommand
    {
        public void Execute()
        {
            if (!canTransfer()) throw new OrderRejectedException("Refueling roles or range are no longer valid.");
            var available = source.Fuel;
            var current = recipient.Fuel;
            if (available < amount || current < 0 || current > capacity - amount)
                throw new OrderRejectedException("Cannot transfer the full fuel amount.");
            source.Fuel = available - amount;
            recipient.Fuel = current + amount;
        }
    }

    public static void Register(double maxDistance, int capacity, int maxAmount)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxDistance);
        if (!double.IsFinite(maxDistance)) throw new ArgumentOutOfRangeException(nameof(maxDistance));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxAmount);
        LocalGameComposition.Register("Authorization.AdditionalTargets", _ => (Action<LocalOrder>)CheckRecipient);
        LocalGameComposition.Register("Commands.Refuel", args =>
        {
            if (args is not [IDictionary<string, object> source, Guid otherId, int amount] ||
                amount <= 0 || amount > maxAmount)
                throw new ArgumentException("Expected recipient ID and a permitted positive fuel amount.");

            // Game.Order has already checked the issuer against the source owner.
            var owner = DuelProfile.OwnerOf(source);
            var recipient = LocalGameComposition.AuthorizedTarget(owner, "ReceiveFuel", otherId);
            if (ReferenceEquals(source, recipient) || !IsShip(source) || !IsShip(recipient))
                throw new ArgumentException("Refueling requires two distinct ships.");

            var repeating = Ioc.Resolve<StepPreparation>("Actions.Preparation").Active;
            var registry = RegisterIoCDependencyGameRegistry.Registry();
            var sourceId = (Guid)source[AddObjectToRegistryCommand.Binding];
            bool CanTransfer() =>
                ReferenceEquals(registry.GetValueOrDefault(otherId), recipient) &&
                IsOwnedShip(source, owner) && IsOwnedShip(recipient, owner) &&
                (!repeating || (Ioc.Resolve<bool>("Authorization.Check", owner, "Start.Refuel", sourceId.ToString()) &&
                                Ioc.Resolve<bool>("Authorization.Check", owner, "ReceiveFuel", otherId.ToString()))) &&
                WithinRange(PositionSnapshot.Read(source), PositionSnapshot.Read(recipient), maxDistance);

            return new Transfer(FuelMovement.Tank(source), FuelMovement.Tank(recipient), amount, capacity, CanTransfer);
        });
    }

    private static void CheckRecipient(LocalOrder order)
    {
        if (order is { Action: "Refuel", Parameters: [Guid recipient, _] })
            LocalGameComposition.AuthorizedTarget(order.Participant, "ReceiveFuel", recipient);
        if (order is { Action: "Start", Parameters: ["Refuel", Guid target, _] })
            LocalGameComposition.AuthorizedTarget(order.Participant, "ReceiveFuel", target);
    }

    private static bool IsShip(IDictionary<string, object> item) =>
        item.TryGetValue("Type", out var role) && Equals(role, "Ship");

    private static bool IsOwnedShip(IDictionary<string, object> item, string owner) =>
        IsShip(item) && item.TryGetValue("Owner", out var actual) && Equals(actual, owner);

    private static bool WithinRange(Vector? a, Vector? b, double distance)
    {
        if (a is not { Dimension: 2 } || b is not { Dimension: 2 }) return false;
        var dx = (double)a.Coordinates[0] - b.Coordinates[0];
        var dy = (double)a.Coordinates[1] - b.Coordinates[1];
        return dx * dx + dy * dy <= distance * distance;
    }
}
