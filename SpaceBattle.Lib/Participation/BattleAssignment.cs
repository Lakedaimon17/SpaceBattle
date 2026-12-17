namespace SpaceBattle.Lib;

public sealed record AssignedFleet(Guid ApplicationId, string PlayerId, Guid ProgramVersionId,
    string FleetId, Guid ShipId, Guid? TankerId);

public sealed class BattleAssignment
{
    public Guid Id { get; }
    public Guid ProposalId { get; }
    public Guid GameId { get; }
    public BattleConfiguration Configuration { get; }
    public IReadOnlyList<AssignedFleet> Fleets { get; }

    internal BattleAssignment(Guid id, MatchProposal proposal, Guid gameId)
    {
        Id = id;
        ProposalId = proposal.Id;
        GameId = gameId;
        Configuration = proposal.Configuration;
        var refueling = Configuration.Rules.Any(rule => rule.Name == "Refueling");
        Fleets = Array.AsReadOnly(proposal.Applications.Select((application, index) =>
            new AssignedFleet(application.Id, application.PlayerId, application.ProgramVersionId,
                $"fleet-{index + 1}", ObjectId(index, 1), refueling ? ObjectId(index, 2) : null)).ToArray());
    }

    // Object addresses are local to the game. The same seat has the same IDs in a different battle.
    private static Guid ObjectId(int index, short slot) => new(index + 1, slot, 0, new byte[8]);
}
