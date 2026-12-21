using SpaceBattle.Lib;

namespace SpaceBattle.Server;

public sealed record PlayerAssignment(Guid Id, Guid GameId, AssignedFleet Fleet);
public sealed record PlayerProposal(Guid Id, ProposalStatus Status, BattleConfiguration Configuration,
    Guid ApplicationId, IReadOnlyList<string> Players, IReadOnlyList<string> ConfirmedPlayers,
    PlayerAssignment? Assignment);
public sealed record PlayerResult(Guid GameId, long TickNumber, BattleOutcome Outcome);

public sealed class DeclineForbiddenException : UnauthorizedAccessException { }

public interface IParticipant
{
    PlayerProgramVersion UploadProgram(string language, string source);
    PlayerProgramVersion GetProgram(Guid id);
    PlayerProgramVersion? GetLatestProgram();
    BattleApplication SubmitApplication(Guid programVersionId, params BattleConfiguration[] configurations);
    BattleApplication GetApplication(Guid id);
    IReadOnlyList<BattleApplication> GetApplications();
    void WithdrawApplication(Guid id);
    void StopParticipation();
    PlayerProposal GetProposal(Guid id);
    IReadOnlyList<PlayerProposal> GetProposals();
    void ConfirmProposal(Guid id);
    void DeclineProposal(Guid id);
    PlayerResult GetResult(Guid gameId);
    IReadOnlyList<PlayerResult> GetHistory();
    PlayerStatistics GetStatistics();
    IReadOnlyList<RatingEntry> GetRatingTable();
}

// One request at a time under the host lock. No player can obtain the trusted game service.
internal sealed class Participant(HostSessions host, PlayerSession session) : IParticipant
{
    private T Use<T>(Func<LocalParticipation, PlayerContext, T> action) => host.UsePlayer(session, action);

    public PlayerProgramVersion UploadProgram(string language, string source) =>
        Use((service, player) => service.UploadProgram(player, language, source));

    public PlayerProgramVersion GetProgram(Guid id) => Use((service, player) => service.GetProgram(player, id));
    public PlayerProgramVersion? GetLatestProgram() => Use((service, player) => service.GetLatestProgram(player));

    public BattleApplication SubmitApplication(Guid programVersionId, params BattleConfiguration[] configurations) =>
        Use((service, player) =>
        {
            var application = service.SubmitApplication(player, programVersionId, configurations);
            MatchAvailable(service);
            return application;
        });

    public BattleApplication GetApplication(Guid id) =>
        Use((service, player) => service.GetApplication(player, id));

    public IReadOnlyList<BattleApplication> GetApplications() =>
        Use((service, player) => service.GetApplications(player));

    private static void MatchAvailable(LocalParticipation service)
    {
        // Each proposal reserves its applications. Stop when no complete roster remains.
        while (service.Match() is not null) { }
    }

    private void Release(Action<LocalParticipation, PlayerContext> change) => Use((service, player) =>
    {
        change(service, player);
        MatchAvailable(service);
        return true;
    });

    public void WithdrawApplication(Guid id) => Release((service, player) => service.WithdrawApplication(player, id));
    public void StopParticipation() => Release((service, player) => service.StopParticipation(player));
    public void DeclineProposal(Guid id) => Release((service, player) =>
    {
        // A foreign proposal is hidden. Only a member can learn the policy decision.
        service.GetProposal(player, id);
        try { service.DeclineProposal(player, id); }
        catch (UnauthorizedAccessException) { throw new DeclineForbiddenException(); }
    });

    public void ConfirmProposal(Guid id) => Use((service, player) =>
    {
        service.ConfirmProposal(player, id);
        if (service.GetProposal(player, id).Status == ProposalStatus.Confirmed)
            service.Assign(Guid.NewGuid(), id, Guid.NewGuid());
        return true;
    });

    private static PlayerProposal View(MatchProposal proposal, string playerId)
    {
        var own = proposal.Applications.Single(a => a.PlayerId == playerId);
        var assignment = proposal.Assignment;
        return new PlayerProposal(proposal.Id, proposal.Status, proposal.Configuration, own.Id,
            proposal.Applications.Select(a => a.PlayerId).ToArray(), proposal.ConfirmedPlayers.ToArray(),
            assignment is null ? null : new PlayerAssignment(assignment.Id, assignment.GameId,
                assignment.Fleets.Single(f => f.PlayerId == playerId)));
    }

    public PlayerProposal GetProposal(Guid id) =>
        Use((service, player) => View(service.GetProposal(player, id), player.PlayerId));

    public IReadOnlyList<PlayerProposal> GetProposals() => Use((service, player) =>
        service.GetProposals(player).Select(p => View(p, player.PlayerId)).ToArray());

    private static PlayerResult Result(BattleResult result) =>
        new(result.GameId, result.TickNumber, result.Outcome);

    public PlayerResult GetResult(Guid gameId) =>
        Use((service, player) => Result(service.GetResult(player, gameId)));

    public IReadOnlyList<PlayerResult> GetHistory() =>
        Use((service, player) => service.GetHistory(player).Select(Result).ToArray());

    public PlayerStatistics GetStatistics() => Use((service, player) => service.GetStatistics(player));
    public IReadOnlyList<RatingEntry> GetRatingTable() => Use((service, player) => service.GetRatingTable(player));
}
