using SpaceBattle.Lib;

namespace SpaceBattle.Tests;

public sealed class ControlDuelTests : ScopedTest
{
    [Fact]
    public void OneShotAndSkipsProduceOneCommittedHitAndVictoryOnTickFive()
    {
        var scope = Ioc.Resolve<object>("IoC.Scope.Current");
        var hits = new List<BattleChange>();
        var service = new LocalParticipation(() => StartingFleets.Register(assignment =>
        {
            StartingFleets.Configure(assignment);
            Func<object[], object> observe = args =>
            {
                var change = (BattleChange)args[0];
                if (change.Kind == BattleChangeKind.Hit) hits.Add(change);
                return Ioc.Resolve<Func<BattleOutcome>>("Battle.Outcome")();
            };
            Ioc.Resolve<App.ICommand>("IoC.Register", "Battle.Evaluate", observe).Execute();
        }));

        var rules = new BattleConfiguration(2, [new("Victory.LastFleet")]);
        PlayerContext Apply(string login)
        {
            service.Register(login, "pass");
            var player = service.Login(login, "pass");
            var version = service.UploadProgram(player, "python", "pass");
            service.SubmitApplication(player, version.Id, rules);
            return player;
        }

        var shooter = Apply("shooter");
        var opponent = Apply("opponent");
        var proposal = Assert.IsType<MatchProposal>(service.Match());
        service.ConfirmProposal(shooter, proposal.Id);
        service.ConfirmProposal(opponent, proposal.Id);
        var game = Guid.NewGuid();
        var battle = service.Assign(Guid.NewGuid(), proposal.Id, game);
        var ship = battle.Fleets[0].ShipId;
        var target = battle.Fleets[1].ShipId;
        Assert.Equal([shooter.PlayerId, opponent.PlayerId], battle.Fleets.Select(f => f.PlayerId));

        var initial = service.Games.State(game);
        Assert.Equal(0, initial.Number);
        Assert.Equal(new Vector(0, 0), initial.Positions[ship]);
        Assert.Equal(new Vector(8, 0), initial.Positions[target]);

        // At N=0 the opponent skips. At N=1..4 both skip.
        var tick = service.Advance(game, new PlayerOrder(shooter, "Fire", ship));
        Assert.Equal(OrderStatus.Executed, Assert.Single(tick.Orders).Status);
        var shot = Assert.Single(tick.Positions.Keys.Except([ship, target]));
        for (var n = 1; n <= 4; n++)
        {
            Assert.Equal(n, tick.Number);
            Assert.Equal(new Vector(2 * (n - 1), 0), tick.Positions[shot]);
            Assert.False(tick.Outcome.IsFinished);
            Assert.Empty(hits);
            tick = service.Advance(game);
        }

        Assert.Equal(5, tick.Number);
        Assert.Equal(new BattleChange(BattleChangeKind.Hit, shot, "Hit", OtherId: target), Assert.Single(hits));
        Assert.Equal(ship, Assert.Single(tick.Positions.Keys));
        Assert.Equal(shooter.PlayerId, tick.Winner);
        Assert.Equal(tick.Outcome, service.GetResult(opponent, game).Outcome);
        Assert.Single(service.GetHistory(shooter));
        Assert.Same(scope, Ioc.Resolve<object>("IoC.Scope.Current"));
    }
}
