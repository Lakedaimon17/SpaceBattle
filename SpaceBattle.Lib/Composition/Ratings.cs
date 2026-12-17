namespace SpaceBattle.Lib;

public static class Ratings
{
    internal static void RegisterDefaults()
    {
        Register(After);
        RegisterSystem(() => new StandardRatingSystem((result, previous) =>
            Ioc.Resolve<IReadOnlyDictionary<string, int>>("Participation.Rating", result, previous)));
    }

    public static void RegisterSystem(Func<IRatingSystem> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        LocalGameComposition.Register("Participation.RatingSystem", _ => create());
    }

    private static int After(string playerId, BattleResult result, IReadOnlyDictionary<string, int> previous)
    {
        var current = previous[playerId];
        if (result.Outcome.Status == BattleStatus.Draw) return current;
        return result.Outcome.Winner == playerId ? checked(current + 20) : Math.Max(0, current - 20);
    }

    public static void Register(RatingRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        LocalGameComposition.Register("Participation.Rating", args =>
        {
            var result = (BattleResult)args[0];
            var previous = (IReadOnlyDictionary<string, int>)args[1];
            return result.Assignment.Fleets.ToDictionary(f => f.PlayerId, f => rule(f.PlayerId, result, previous));
        });
    }
}
