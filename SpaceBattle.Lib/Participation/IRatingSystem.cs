namespace SpaceBattle.Lib;

/// <summary>
/// An immutable rating snapshot. Enroll and After return the next snapshot without
/// changing the current one. After may be retried if publication fails.
/// </summary>
public interface IRatingSystem
{
    IRatingSystem Enroll(string playerId);
    IRatingSystem After(BattleResult result);
    IEnumerable<RatingEntry> Table();
    bool CanDecline(string playerId, MatchProposal proposal);
}
