namespace SpaceBattle.Lib;

public sealed class MatchHistory
{
    private readonly Dictionary<(string, string), int> _meetings;
    private readonly IReadOnlySet<Guid>[] _declined;

    public MatchHistory(params (string First, string Second)[] meetings)
    {
        _meetings = meetings.GroupBy(pair => Pair(pair.First, pair.Second))
            .ToDictionary(group => group.Key, group => group.Count());
        _declined = [];
    }

    private MatchHistory(MatchHistory history, IEnumerable<MatchProposal> proposals)
    {
        _meetings = history._meetings;
        _declined = proposals.Where(p => p.Status == ProposalStatus.Declined).Select(p => p.Ids).ToArray();
    }

    internal MatchHistory WithDeclines(IEnumerable<MatchProposal> proposals) => new(this, proposals);

    public int Meetings(string first, string second) => _meetings.GetValueOrDefault(Pair(first, second));

    public bool WasDeclined(IEnumerable<Guid> ids) => _declined.Any(set => set.SetEquals(ids));

    private static (string, string) Pair(string a, string b) => string.CompareOrdinal(a, b) < 0 ? (a, b) : (b, a);
}
