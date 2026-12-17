namespace SpaceBattle.Lib;

public sealed record RatingEntry(string PlayerId, int Rating)
{
    public string? Label { get; init; }
}

public delegate int RatingRule(string playerId, BattleResult result, IReadOnlyDictionary<string, int> previous);
