namespace SpaceBattle.Lib;

internal sealed class FewestMeetingsStrategy : IMatchStrategy
{
    public MatchCandidate? Select(IReadOnlyList<BattleApplication> applications, MatchHistory history)
    {
        var groups = applications.SelectMany((item, index) => item.Configurations.Distinct()
            .Select(rule => (Index: index, Rule: rule))).GroupBy(pair => pair.Rule, pair => pair.Index);

        int[] best = [];
        long minimum = long.MaxValue;
        foreach (var group in groups)
        {
            var size = group.Key.FleetCount;
            var pool = group.ToArray();
            if (pool.Select(i => applications[i].PlayerId).Distinct().Count() < size) continue;

            var selected = new int[size];
            var players = new HashSet<string>();
            Search(0, 0, 0);

            // Enumerate in submission order. Additional pairs cannot reduce the score.
            bool Search(int start, int depth, long score)
            {
                if (depth == size)
                {
                    if (history.WasDeclined(selected.Select(i => applications[i].Id))) return false;
                    if (score < minimum || selected.AsSpan().SequenceCompareTo(best) < 0)
                    {
                        minimum = score;
                        best = selected.ToArray();
                    }
                    return score == 0;
                }

                for (int i = start; i <= pool.Length - (size - depth); i++)
                {
                    var player = applications[pool[i]].PlayerId;
                    if (players.Contains(player)) continue;
                    var total = score + players.Sum(other => (long)history.Meetings(player, other));
                    if (total > minimum) continue;
                    selected[depth] = pool[i];
                    players.Add(player);
                    if (Search(i + 1, depth + 1, total)) return true;
                    players.Remove(player);
                }
                return false;
            }
        }

        if (best.Length == 0) return null;
        var roster = best.Select(i => applications[i]).ToArray();
        var configuration = roster[0].Configurations.First(c =>
            c.FleetCount == roster.Length && roster.All(item => item.Configurations.Contains(c)));
        return new MatchCandidate(roster.Select(item => item.Id), configuration);
    }
}
