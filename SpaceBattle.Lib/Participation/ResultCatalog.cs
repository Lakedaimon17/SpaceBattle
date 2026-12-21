using System.Collections.Immutable;

namespace SpaceBattle.Lib;

internal sealed class ResultCatalog(Func<string, PlayerStatistics, BattleResult, PlayerStatistics> update)
{
    private sealed record Snapshot(
        ImmutableDictionary<Guid, BattleResult> Results,
        ImmutableDictionary<string, PlayerStatistics> Statistics,
        ImmutableDictionary<string, ImmutableList<BattleResult>> Histories,
        MatchHistory Meetings);

    private volatile Snapshot _published = new(ImmutableDictionary<Guid, BattleResult>.Empty,
        ImmutableDictionary<string, PlayerStatistics>.Empty,
        ImmutableDictionary<string, ImmutableList<BattleResult>>.Empty, new MatchHistory());
    private readonly Dictionary<Guid, (BattleAssignment Assignment, TickResult Tick)> _pending = [];

    internal MatchHistory Meetings => _published.Meetings;

    internal PlayerStatistics Statistics(string playerId) => _published.Statistics.GetValueOrDefault(playerId);

    internal IReadOnlyList<BattleResult> History(string playerId) =>
        _published.Histories.GetValueOrDefault(playerId, ImmutableList<BattleResult>.Empty);

    internal BattleResult Get(string playerId, Guid gameId)
    {
        var result = _published.Results[gameId];
        if (!result.Assignment.Fleets.Any(f => f.PlayerId == playerId))
            throw new UnauthorizedAccessException("Only a participant can read this battle result.");
        return result;
    }

    // Only the assigned game's completion callback can supply a new final tick.
    internal void Capture(BattleAssignment assignment, TickResult tick)
    {
        if (tick.Winner is string winner && !assignment.Fleets.Any(f => f.PlayerId == winner))
            throw new InvalidOperationException("The winner does not belong to this battle.");
        lock (_pending) _pending.Add(assignment.GameId, (assignment, tick));
    }

    internal BattleResult Publish(Guid gameId, TickResult? delivery = null)
    {
        if (Monitor.IsEntered(_pending))
            throw new InvalidOperationException("Cannot publish another result during a statistics update.");

        lock (_pending)
        {
            var before = _published;
            if (before.Results.TryGetValue(gameId, out var existing))
            {
                CheckDelivery(existing, delivery);
                return existing;
            }

            var (assignment, tick) = _pending[gameId];
            var result = new BattleResult(assignment, tick.Outcome, tick.Number);
            CheckDelivery(result, delivery);

            var statistics = before.Statistics;
            var histories = before.Histories;
            foreach (var fleet in assignment.Fleets)
            {
                var player = fleet.PlayerId;
                var next = update(player, statistics.GetValueOrDefault(player), result);
                statistics = statistics.SetItem(player, next);
                var history = histories.GetValueOrDefault(player, ImmutableList<BattleResult>.Empty);
                histories = histories.SetItem(player, history.Add(result));
            }

            // Readers see the old snapshot until every participant and pair is ready.
            _published = new Snapshot(before.Results.Add(gameId, result), statistics, histories,
                before.Meetings.After(assignment.Fleets));
            _pending.Remove(gameId);
            return result;
        }
    }

    private static void CheckDelivery(BattleResult result, TickResult? delivery)
    {
        if (delivery != null && (delivery.Number != result.TickNumber || delivery.Outcome != result.Outcome))
            throw new InvalidOperationException("The delivered result conflicts with the final tick.");
    }
}
