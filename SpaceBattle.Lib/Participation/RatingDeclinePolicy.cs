namespace SpaceBattle.Lib;

internal static class RatingDeclinePolicy
{
    internal static bool Allows(string player, MatchProposal proposal, IReadOnlyDictionary<string, int> ratings)
    {
        var own = ratings[player];
        return own > 0 && proposal.Applications.Any(application =>
            application.PlayerId != player && 2L * ratings[application.PlayerId] <= own);
    }
}
