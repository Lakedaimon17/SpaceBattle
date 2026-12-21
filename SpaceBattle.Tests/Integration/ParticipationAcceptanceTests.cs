using SpaceBattle.Lib;

namespace SpaceBattle.Tests;

public sealed class ParticipationAcceptanceTests : ScopedTest
{
    private static object Scope => Ioc.Resolve<object>("IoC.Scope.Current");
    private static BattleConfiguration Duel => new(2,
        [new("Victory.LastFleet"), new("FuelMovement", ("Cost", "4")), new("Ammunition")]);
    private static BattleConfiguration Training => new(2, [new("Victory.Training")]);

    // Among compatible duels prefer a rematch, preserving submission order on ties.
    private sealed class Rematches : IMatchStrategy
    {
        public MatchHistory Last { get; private set; } = new();

        public MatchCandidate? Select(IReadOnlyList<BattleApplication> applications, MatchHistory history)
        {
            Last = history;
            return (from i in Enumerable.Range(0, applications.Count)
                    let first = applications[i]
                    from second in applications.Skip(i + 1)
                    where first.PlayerId != second.PlayerId && !history.WasDeclined([first.Id, second.Id])
                    from rules in first.Configurations.Intersect(second.Configurations)
                    where rules.FleetCount == 2
                    orderby history.Meetings(first.PlayerId, second.PlayerId) descending
                    select new MatchCandidate([first.Id, second.Id], rules)).FirstOrDefault();
        }
    }

    private static void Register(string key, Func<object[], object> factory) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", key, factory).Execute();

    private sealed class Step(Action run) : ICommand
    {
        public void Execute() => run();
    }

    private static void ConfigureFleets(BattleAssignment assignment)
    {
        if (!assignment.Configuration.Equals(Training))
        {
            StartingFleets.Configure(assignment);
            return;
        }

        var players = assignment.Fleets.ToDictionary(f => f.FleetId, f => f.PlayerId);
        var grants = new Dictionary<string, Dictionary<string, IEnumerable<string>>>();
        Register("Battle.Participants", _ => players);
        Register("Authorization.GetPermissions", args => grants[(string)args[0]]);
        for (var i = 0; i < assignment.Fleets.Count; i++)
        {
            var fleet = assignment.Fleets[i];
            grants[fleet.PlayerId] = new() { [fleet.ShipId.ToString()] = i == 0 ? ["Rotate"] : ["Move"] };
            Ioc.Resolve<ICommand>("Game.Registry.Add", fleet.ShipId, new Dictionary<string, object>
            {
                ["Type"] = "Ship", ["Owner"] = fleet.PlayerId, ["Fleet"] = fleet.FleetId,
                ["Position"] = new Vector(i * 8, 0), ["Velocity"] = new Vector(-1, 0), ["Radius"] = .25,
                ["Angle"] = new Angle(0, 8), ["AngularVelocity"] = new Angle(1, 8)
            }).Execute();
        }
    }

    private static PlayerContext Join(LocalParticipation service, string login)
    {
        var id = service.Register(login, "pass");
        var player = service.Login(login, "pass");
        Assert.Equal(id, player.PlayerId);
        return player;
    }

    private static MatchProposal Agree(LocalParticipation service, PlayerContext first, PlayerContext second,
        BattleApplication left, BattleApplication right)
    {
        var proposal = Assert.IsType<MatchProposal>(service.Match());
        Assert.Equal(new[] { left.Id, right.Id }, proposal.Applications.Select(item => item.Id));
        service.ConfirmProposal(first, proposal.Id);
        service.ConfirmProposal(second, proposal.Id);
        var agreed = service.GetProposal(first, proposal.Id);
        Assert.Equal(ProposalStatus.Confirmed, agreed.Status);
        return agreed;
    }

    private static void Denied(LocalParticipation service, Guid game, params PlayerOrder[] orders)
    {
        var caller = Scope;
        var before = service.Games.State(game);
        Assert.Throws<UnauthorizedAccessException>(() => service.Advance(game, orders));
        Assert.Same(caller, Scope);
        Assert.Same(before, service.Games.State(game));
    }

    private static void CheckRatings(LocalParticipation service, PlayerContext p, PlayerContext q, PlayerContext r,
        int first, int second, int third)
    {
        var table = service.GetRatingTable(r);
        var ratings = table.ToDictionary(row => row.PlayerId, row => row.Rating);
        Assert.Equal(3, ratings.Count);
        Assert.Equal(first, ratings[p.PlayerId]);
        Assert.Equal(second, ratings[q.PlayerId]);
        Assert.Equal(third, ratings[r.PlayerId]);
        Assert.Equal(table, service.GetRatingTable(p));
    }

    [Fact]
    public void AssignedMacroRollsBackBothWritesAndCanRepeatWithoutChangingTheOtherGame()
    {
        var caller = Scope;
        var failure = new IOException("After moving and charging fuel");
        var moves = 0;
        IDictionary<string, object>? target = null;
        var service = new LocalParticipation(() =>
            BattleRules.Register("FailOnce", _ => () =>
            {
                Register("Game.Action.Decorate", args =>
                {
                    var command = (ICommand)args[2];
                    if (args[1] is not "Move") return command;
                    var ship = (IDictionary<string, object>)args[0];
                    target ??= ship;
                    return new Step(() =>
                    {
                        Assert.Same(target, ship);
                        command.Execute();
                        Assert.Equal(new Vector(1, 0), ship["Position"]);
                        Assert.Equal(0, ship["Fuel"]);
                        if (++moves == 1) throw failure;
                    });
                });
                Register("ExceptionHandler", args => new Step(() =>
                {
                    Assert.Same(failure, args[0]);
                    Assert.Equal(new Vector(0, 0), target!["Position"]);
                    Assert.Equal(4, target["Fuel"]);
                }));
            }));
        var p = Join(service, "P");
        var q = Join(service, "Q");
        var pv = service.UploadProgram(p, "python", "pass");
        var qv = service.UploadProgram(q, "python", "pass");
        BattleAssignment Assign(BattleConfiguration rules)
        {
            var left = service.SubmitApplication(p, pv.Id, rules);
            var right = service.SubmitApplication(q, qv.Id, rules);
            var agreed = Agree(service, p, q, left, right);
            return service.Assign(Guid.NewGuid(), agreed.Id, Guid.NewGuid());
        }

        var a = Assign(new(2, [new("Victory.LastFleet")]));
        var b = Assign(new(2, [new("Victory.LastFleet"), new("FuelMovement", ("Cost", "4")), new("FailOnce")]));
        var ship = a.Fleets[0].ShipId;
        Assert.Equal(ship, b.Fleets[0].ShipId);
        var move = new PlayerOrder(p, "Move", ship);
        var committed = service.Advance(a.GameId, move);
        Assert.Equal(new Vector(1, 0), committed.Positions[ship]);
        var rejected = service.Advance(b.GameId, move);
        Assert.Same(failure, Assert.Single(rejected.Rejections));
        Assert.Same(caller, Scope);
        Assert.Equal(new Vector(0, 0), rejected.Positions[ship]);
        Assert.Same(committed, service.Games.State(a.GameId));

        var start = service.Advance(b.GameId, new PlayerOrder(p, "Start", ship, "Move"));
        Assert.Equal(OrderStatus.Executed, Assert.Single(start.Orders).Status);
        Assert.Equal(1, moves);
        var repeated = service.Advance(b.GameId);
        Assert.Equal(2, moves);
        Assert.Equal(new Vector(1, 0), repeated.Positions[ship]);
        Assert.Equal(0, target!["Fuel"]);
        Assert.Same(committed, service.Games.State(a.GameId));
        Assert.Empty(service.GetHistory(p));
        service.Games.Finish(a.GameId);
        service.Games.Finish(b.GameId);
        Assert.Same(caller, Scope);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoAssignedBattlesSurviveExitAndPublishOnceBeforeTheNextMatch(bool custom)
    {
        var caller = Scope;
        var rematches = new Rematches();
        var service = new LocalParticipation(() =>
        {
            BattleRules.Register("Victory.Training", _ => () => Register("Battle.Evaluate", args =>
                args[0] is BattleChange { Kind: BattleChangeKind.Order, Action: "Move" }
                    ? BattleOutcome.Draw : BattleOutcome.InProgress));
            StartingFleets.Register(ConfigureFleets);
            if (!custom) return;
            Matchmaking.Register(rematches);
            Ratings.Register((id, result, previous) => previous[id] +
                (result.Outcome.Status == BattleStatus.Draw ? 3 : result.Outcome.Winner == id ? 9 : 1));
        });

        var p = Join(service, "P");
        var q = Join(service, "Q");
        var r = Join(service, "R");
        var v1 = service.UploadProgram(p, "python", "pass");
        var qv = service.UploadProgram(q, "javascript", "void 0");
        var rv = service.UploadProgram(r, "python", "pass");
        var pa = service.SubmitApplication(p, v1.Id, Duel);
        var pb = service.SubmitApplication(p, v1.Id, Training);
        var qa = service.SubmitApplication(q, qv.Id, Duel);
        var rb = service.SubmitApplication(r, rv.Id, Training);
        var v2 = service.UploadProgram(p, "python", "pass # v2");
        Assert.Same(v2, service.GetLatestProgram(p));
        Assert.NotEqual(v1.Id, v2.Id);

        var first = Agree(service, p, q, pa, qa);
        var second = Agree(service, p, r, pb, rb);
        var a = service.Assign(Guid.NewGuid(), first.Id, Guid.NewGuid());
        var b = service.Assign(Guid.NewGuid(), second.Id, Guid.NewGuid());
        Assert.Equal(Duel, a.Configuration);
        Assert.Equal(Training, b.Configuration);
        Assert.Equal(new[] { v1.Id, qv.Id }, a.Fleets.Select(f => f.ProgramVersionId));
        Assert.Equal(new[] { v1.Id, rv.Id }, b.Fleets.Select(f => f.ProgramVersionId));
        var ship = a.Fleets[0].ShipId;
        Assert.Equal(ship, b.Fleets[0].ShipId);
        var move = new PlayerOrder(p, "Move", ship);
        var moved = service.Advance(a.GameId, move);
        Assert.Equal(new Vector(1, 0), moved.Positions[ship]);
        Assert.Equal(OrderStatus.Executed, Assert.Single(moved.Orders).Status);
        Denied(service, b.GameId, move);
        Denied(service, a.GameId, new PlayerOrder(p, "Fire", ship), new PlayerOrder(p, "Move", a.Fleets[1].ShipId));
        Denied(service, b.GameId, new PlayerOrder(q, "Move", b.Fleets[1].ShipId));
        Assert.Same(moved, service.Games.State(a.GameId));
        var untouched = service.Games.State(b.GameId);
        Assert.Equal(0, untouched.Number);

        // Even a unanimously accepted proposal cannot start after P leaves.
        var waiting = service.SubmitApplication(p, v2.Id, Duel);
        var queued = service.SubmitApplication(q, qv.Id, Duel);
        var cancelled = Agree(service, p, q, waiting, queued);
        service.StopParticipation(p);
        Assert.Equal(ApplicationStatus.Withdrawn, service.GetApplication(p, waiting.Id).Status);
        Assert.Equal(ApplicationStatus.Active, service.GetApplication(q, queued.Id).Status);
        Assert.Equal(ProposalStatus.Cancelled, service.GetProposal(q, cancelled.Id).Status);
        Assert.Throws<InvalidOperationException>(() => service.Assign(Guid.NewGuid(), cancelled.Id, Guid.NewGuid()));
        Assert.Same(caller, Scope);
        Assert.Null(service.Match());
        Assert.Equal(ApplicationStatus.Assigned, service.GetApplication(p, pa.Id).Status);
        Assert.Equal(ApplicationStatus.Assigned, service.GetApplication(p, pb.Id).Status);

        var empty = service.Advance(a.GameId, move);
        Assert.Equal(OrderStatus.Rejected, Assert.Single(empty.Orders).Status);
        Assert.Equal(moved.Positions[ship], empty.Positions[ship]);
        Assert.Same(caller, Scope);
        CheckRatings(service, p, q, r, 1000, 1000, 1000);
        var win = service.Advance(a.GameId, new PlayerOrder(p, "Fire", ship));
        Assert.Equal(OrderStatus.Executed, Assert.Single(win.Orders).Status);
        for (var step = 0; step < 5 && !win.Outcome.IsFinished; step++) win = service.Advance(a.GameId);
        Assert.Equal(p.PlayerId, win.Winner);
        Assert.Throws<KeyNotFoundException>(() => service.Games.State(a.GameId));
        Assert.Same(caller, Scope);
        var saved = service.GetResult(q, a.GameId);
        Assert.Same(saved, service.RecordResult(a.GameId, win));
        Assert.Same(saved, service.RetryResult(a.GameId));
        Assert.Same(saved, Assert.Single(service.GetHistory(p)));
        Assert.Same(saved, Assert.Single(service.GetHistory(q)));
        Assert.Empty(service.GetHistory(r));
        Assert.Equal(new PlayerStatistics(1, 0, 0), service.GetStatistics(p));
        Assert.Equal(new PlayerStatistics(0, 1, 0), service.GetStatistics(q));
        Assert.Equal(default, service.GetStatistics(r));
        CheckRatings(service, p, q, r, custom ? 1009 : 1020, custom ? 1001 : 980, 1000);
        Assert.Same(untouched, service.Games.State(b.GameId));

        var turn = service.Advance(b.GameId, new PlayerOrder(p, "Rotate", ship));
        Assert.Equal(1, turn.Number);
        Assert.Equal(OrderStatus.Executed, Assert.Single(turn.Orders).Status);
        Assert.False(turn.Outcome.IsFinished);
        var draw = service.Advance(b.GameId, new PlayerOrder(r, "Move", b.Fleets[1].ShipId));
        Assert.Equal(new Vector(7, 0), draw.Positions[b.Fleets[1].ShipId]);
        Assert.Equal(BattleOutcome.Draw, draw.Outcome);
        Assert.Throws<KeyNotFoundException>(() => service.Games.State(b.GameId));
        Assert.Same(caller, Scope);
        var tied = service.RecordResult(b.GameId, draw);
        Assert.Equal(new[] { saved, tied }, service.GetHistory(p));
        Assert.Same(saved, Assert.Single(service.GetHistory(q)));
        Assert.Same(tied, Assert.Single(service.GetHistory(r)));
        Assert.Equal(new PlayerStatistics(1, 0, 1), service.GetStatistics(p));
        Assert.Equal(new PlayerStatistics(0, 1, 0), service.GetStatistics(q));
        Assert.Equal(new PlayerStatistics(0, 0, 1), service.GetStatistics(r));
        CheckRatings(service, p, q, r, custom ? 1012 : 1020, custom ? 1001 : 980, custom ? 1003 : 1000);

        // P returns only through a new application. Q's waiting application is still the oldest.
        Assert.Null(service.Match());
        var returned = service.SubmitApplication(p, v2.Id, Duel);
        var fresh = service.SubmitApplication(r, rv.Id, Duel);
        var next = Assert.IsType<MatchProposal>(service.Match());
        Assert.Equal(new[] { queued.Id, custom ? returned.Id : fresh.Id }, next.Applications.Select(item => item.Id));
        if (custom)
        {
            Assert.Equal(1, rematches.Last.Meetings(p.PlayerId, q.PlayerId));
            Assert.Equal(1, rematches.Last.Meetings(p.PlayerId, r.PlayerId));
            Assert.Equal(0, rematches.Last.Meetings(q.PlayerId, r.PlayerId));
        }
        Assert.Same(caller, Scope);
    }
}
