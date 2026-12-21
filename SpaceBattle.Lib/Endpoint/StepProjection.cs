using System.Collections.Immutable;

namespace SpaceBattle.Lib;

public sealed record ObservedObject(string Type, ImmutableArray<int> Position);
public sealed record HitEvent(Guid GameId, long Tick, int Index, Guid Projectile, Guid Target);

public sealed record ObserverFrame(Guid GameId, long Number, BattleOutcome Outcome,
    ImmutableDictionary<Guid, ObservedObject> Objects, ImmutableArray<HitEvent> Hits);

public sealed record AgentShip(Guid Id, Angle? Course, int? Fuel, int? Ammo);
public enum ReplyEffect { Executed, Deferred, Rejected, Skipped, TimedOut }
public enum OrderFailure { InsufficientFuel, AccessDenied, MissingTarget, RuleRejected }

public sealed record ReplyOutcome(ReplyDecision? Receipt, long Tick, ReplyEffect Effect, OrderFailure? Reason = null);

public sealed record AgentFrame(ObserverFrame Battle, ImmutableArray<AgentShip> Ships,
    ImmutableArray<ReplyOutcome> Outcomes);

// Built while the registry still belongs to this tick. Only the selected view leaves the host.
public sealed record StepProjection(ObserverFrame Observer, ImmutableDictionary<string, AgentFrame> Agents)
{
    public static StepProjection Capture(BattleAssignment assignment, TickResult tick, IReadOnlyList<StepAnswer> answers)
    {
        var registry = RegisterIoCDependencyGameRegistry.Registry();
        var objects = ImmutableDictionary.CreateBuilder<Guid, ObservedObject>();
        var ships = new Dictionary<string, List<AgentShip>>();
        foreach (var (id, position) in tick.Positions)
        {
            var item = registry[id];
            if (DuelProfile.ObjectType(item) is not string type) continue;
            objects.Add(id, new ObservedObject(type, [.. position.Coordinates]));
            if (type != "Ship" || DuelProfile.ShipOwner(item) is not string owner) continue;
            if (!ships.TryGetValue(owner, out var owned)) ships.Add(owner, owned = []);
            item.TryGetValue("Angle", out var course);
            item.TryGetValue("Fuel", out var fuel);
            item.TryGetValue("Ammo", out var ammo);
            owned.Add(new AgentShip(id, course as Angle, fuel as int?, ammo as int?));
        }

        var hits = tick.Hits.Select((pair, index) =>
            new HitEvent(assignment.GameId, tick.Number, index, pair.Projectile, pair.Target)).ToImmutableArray();
        var observer = new ObserverFrame(assignment.GameId, tick.Number, tick.Outcome, objects.ToImmutable(), hits);
        var reports = assignment.Fleets.ToDictionary(f => f.PlayerId, _ => new List<ReplyOutcome>());
        foreach (var order in tick.Orders)
            if (order.Receipt is { } receipt)
                reports[receipt.PlayerId].Add(Report(receipt, tick.Number, order));
        foreach (var answer in answers)
            if (answer.Order is null)
                reports[answer.PlayerId].Add(new ReplyOutcome(answer.Receipt, tick.Number,
                    answer.Receipt is null ? ReplyEffect.TimedOut : ReplyEffect.Skipped));

        return new StepProjection(observer, reports.ToImmutableDictionary(pair => pair.Key,
            pair => new AgentFrame(observer, [.. ships.GetValueOrDefault(pair.Key, [])], [.. pair.Value])));
    }

    private static ReplyOutcome Report(ReplyDecision receipt, long tick, OrderOutcome order)
    {
        if (order.Status == OrderStatus.Deferred) return new(receipt, tick, ReplyEffect.Deferred);
        if (order.Status == OrderStatus.Executed) return new(receipt, tick, ReplyEffect.Executed);
        var reason = order.Error switch
        {
            UnauthorizedAccessException => OrderFailure.AccessDenied,
            KeyNotFoundException => OrderFailure.MissingTarget,
            OrderRejectedException rejected => rejected.Reason,
            _ => OrderFailure.RuleRejected
        };
        return new(receipt, tick, ReplyEffect.Rejected, reason);
    }
}
