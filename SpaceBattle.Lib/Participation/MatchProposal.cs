using System.Collections.Immutable;

namespace SpaceBattle.Lib;

public enum ProposalStatus { Pending, Confirmed, Declined, Cancelled }

public sealed record MatchProposal
{
    public Guid Id { get; } = Guid.NewGuid();
    public IReadOnlyList<BattleApplication> Applications { get; }
    public BattleConfiguration Configuration { get; }
    private ImmutableHashSet<string> Votes { get; init; } = ImmutableHashSet<string>.Empty;
    public IReadOnlySet<string> ConfirmedPlayers => Votes;
    public ProposalStatus Status { get; internal init; } = ProposalStatus.Pending;

    internal MatchProposal(BattleApplication[] applications, BattleConfiguration configuration)
    {
        Applications = Array.AsReadOnly(applications);
        Ids = applications.Select(a => a.Id).ToImmutableHashSet();
        Configuration = configuration;
    }

    internal bool IsOpen => Status is ProposalStatus.Pending or ProposalStatus.Confirmed;
    internal bool Includes(string playerId) => Applications.Any(a => a.PlayerId == playerId);
    internal IReadOnlySet<Guid> Ids { get; }

    internal MatchProposal Confirm(string playerId)
    {
        if (Votes.Contains(playerId)) return this;
        var votes = Votes.Add(playerId);
        return this with
        {
            Votes = votes,
            Status = votes.Count == Applications.Count ? ProposalStatus.Confirmed : ProposalStatus.Pending
        };
    }
}
