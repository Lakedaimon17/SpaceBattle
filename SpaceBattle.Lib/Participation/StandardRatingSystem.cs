using System.Collections.Immutable;

namespace SpaceBattle.Lib;

internal sealed record StandardRatingSystem(
    Func<BattleResult, IReadOnlyDictionary<string, int>, IReadOnlyDictionary<string, int>> Calculate)
    : IRatingSystem
{
    private ImmutableDictionary<string, int> Scores { get; init; } = ImmutableDictionary<string, int>.Empty;

    public IRatingSystem Enroll(string playerId) => Scores.ContainsKey(playerId)
        ? this : this with { Scores = Scores.Add(playerId, 1000) };

    public IRatingSystem After(BattleResult result)
    {
        var previous = result.Assignment.Fleets.ToImmutableDictionary(f => f.PlayerId, f => Scores[f.PlayerId]);
        var changes = Calculate(result, previous).ToImmutableDictionary(StringComparer.Ordinal);
        if (changes.Count != previous.Count)
            throw new InvalidOperationException("Expected one rating per participant.");
        foreach (var player in previous.Keys)
            if (changes[player] < 0) throw new InvalidOperationException("A rating cannot be negative.");
        return this with { Scores = Scores.SetItems(changes) };
    }

    public IEnumerable<RatingEntry> Table() => Scores.Select(pair => new RatingEntry(pair.Key, pair.Value))
        .OrderByDescending(entry => entry.Rating)
        .ThenBy(entry => entry.PlayerId, StringComparer.Ordinal);

    public bool CanDecline(string playerId, MatchProposal proposal) =>
        RatingDeclinePolicy.Allows(playerId, proposal, Scores);
}
