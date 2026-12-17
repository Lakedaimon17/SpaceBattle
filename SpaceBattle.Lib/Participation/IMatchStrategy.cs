namespace SpaceBattle.Lib;

public interface IMatchStrategy
{
    MatchCandidate? Select(IReadOnlyList<BattleApplication> applications, MatchHistory history);
}
