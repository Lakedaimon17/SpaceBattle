using SpaceBattle.Lib;
using SpaceBattle.Server;

namespace SpaceBattle.Tests;

public sealed class ParticipationHostTests
{
    private static readonly BattleConfiguration Duel = new(2, [new("Victory.LastFleet")]);

    private static IParticipant Enter(IParticipationApi api, string name)
    {
        api.Register(name, "password");
        return api.For(api.Login(name, "password"));
    }

    [Fact]
    public async Task TheHostMatchesAndAssignsOnlyAfterBothParticipantsConfirm()
    {
        await using var host = await ServerHost.StartAsync();
        var api = Assert.IsType<HttpParticipationEndpoint>(host.Participation).Api;
        var first = Enter(api, "first");
        var second = Enter(api, "second");
        var version = first.UploadProgram("python", "pass");
        first.SubmitApplication(version.Id, Duel);
        Assert.Empty(first.GetProposals());
        second.SubmitApplication(second.UploadProgram("javascript", "play()").Id, Duel);
        var proposal = Assert.Single(second.GetProposals());
        first.ConfirmProposal(proposal.Id);
        first.ConfirmProposal(proposal.Id);
        Assert.Null(first.GetProposal(proposal.Id).Assignment);
        first.UploadProgram("python", "new_version()");
        second.ConfirmProposal(proposal.Id);

        var a = first.GetProposal(proposal.Id).Assignment!;
        var b = second.GetProposal(proposal.Id).Assignment!;
        Assert.Equal(a.GameId, b.GameId);
        Assert.NotEqual(a.Fleet.ShipId, b.Fleet.ShipId);
        Assert.Equal(version.Id, a.Fleet.ProgramVersionId);
        Assert.Equal(ApplicationStatus.Assigned, Assert.Single(first.GetApplications()).Status);
        first.StopParticipation();
        Assert.Equal(a, first.GetProposal(proposal.Id).Assignment);
        await host.StopAsync();
        Assert.Throws<ObjectDisposedException>(() => first.GetApplications());
    }
}
