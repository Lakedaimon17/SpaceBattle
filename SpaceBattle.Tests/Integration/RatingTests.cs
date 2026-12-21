using System.Collections.Immutable;
using SpaceBattle.Lib;

namespace SpaceBattle.Tests;

public sealed class RatingTests : ScopedTest
{
    private static object Scope => Ioc.Resolve<object>("IoC.Scope.Current");

    private sealed class Identity : IPlayerIdentity
    {
        public string Register(string login, string password) => login;
        public string Verify(string login, string password) => login;
    }

    private static LocalParticipation Create(Action? configure = null) => new(() =>
    {
        Ioc.Resolve<App.ICommand>("IoC.Register", "Participation.Identity", (object[] _) => new Identity()).Execute();
        BattleRules.Register("Victory.Test", _ => () =>
        {
            Func<object[], object> evaluate = args =>
                args[0] is BattleChange { Kind: BattleChangeKind.Order, Participant: string id }
                    ? BattleOutcome.Victory(id) : BattleOutcome.Draw;
            Ioc.Resolve<App.ICommand>("IoC.Register", "Battle.Evaluate", evaluate).Execute();
        });
        configure?.Invoke();
    });

    private static MatchProposal Propose(LocalParticipation service, params PlayerContext[] players)
    {
        var rules = new BattleConfiguration(players.Length, [new("Victory.Test")]);
        foreach (var player in players)
        {
            var version = service.UploadProgram(player, "python", "pass");
            service.SubmitApplication(player, version.Id, rules);
        }
        return Assert.IsType<MatchProposal>(service.Match());
    }

    private static BattleAssignment Assign(LocalParticipation service, params PlayerContext[] players)
    {
        var proposal = Propose(service, players);
        foreach (var player in players) service.ConfirmProposal(player, proposal.Id);
        return service.Assign(Guid.NewGuid(), proposal.Id, Guid.NewGuid());
    }

    private static TickResult Win(LocalParticipation service, BattleAssignment battle, PlayerContext player) =>
        service.Advance(battle.GameId, new PlayerOrder(player, "Move", battle.Fleets[0].ShipId));

    // This system knows only membership and promotions. It never uses the points formula.
    private sealed record Leagues(ImmutableDictionary<string, string> Members, Action<BattleResult> OnResult)
        : IRatingSystem
    {
        public IRatingSystem Enroll(string playerId) => Members.ContainsKey(playerId)
            ? this : this with { Members = Members.Add(playerId, "Bronze") };

        public IRatingSystem After(BattleResult result)
        {
            OnResult(result);
            return result.Outcome.Winner is string winner
                ? this with { Members = Members.SetItem(winner, "Gold") } : this;
        }

        public IEnumerable<RatingEntry> Table() => Members.OrderByDescending(pair => pair.Value, StringComparer.Ordinal)
            .ThenByDescending(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new RatingEntry(pair.Key, pair.Value == "Gold" ? 1 : 2) { Label = pair.Value });

        public bool CanDecline(string playerId, MatchProposal proposal) =>
            proposal.Applications.Any(a => Members[a.PlayerId] != Members[playerId]);
    }

    [Fact]
    public void SystemAndFormulaAreIndependentForTheSamePlayersAndShipIds()
    {
        var caller = Scope;
        var creations = 0;
        var updates = 0;
        var leagues = Create(() =>
        {
            Ratings.RegisterSystem(() =>
            {
                creations++;
                Assert.NotSame(caller, Scope);
                return new Leagues(ImmutableDictionary<string, string>.Empty, _ => updates++);
            });
            Ratings.Register((_, _, _) => throw new InvalidOperationException("Unexpected numeric calculation."));
        });
        var points = Create(() => Ratings.Register((id, _, scores) => scores[id] + 8));
        leagues.Register("a", "pass");
        var b = leagues.Login("b", "pass");
        var before = leagues.GetRatingTable(b);
        Assert.Equal(new[] { "b", "a" }, before.Select(row => row.PlayerId));
        Assert.All(before, row => Assert.Equal("Bronze", row.Label));
        var a = leagues.Login("a", "pass");
        var x = points.Login("a", "pass");
        var y = points.Login("b", "pass");
        var first = Assign(leagues, a, b);
        var second = Assign(points, x, y);
        Assert.Equal(first.Fleets[0].ShipId, second.Fleets[0].ShipId);
        var tick = Win(leagues, first, a);
        Win(points, second, x);
        leagues.RecordResult(first.GameId, tick);
        leagues.RetryResult(first.GameId);
        Assert.Equal(1, creations);
        Assert.Equal(1, updates);
        var table = leagues.GetRatingTable(leagues.Login("a", "pass"));
        Assert.Equal(new RatingEntry("a", 1) { Label = "Gold" }, table[0]);
        Assert.Equal(new RatingEntry("b", 2) { Label = "Bronze" }, table[1]);
        Assert.Throws<NotSupportedException>(() => ((IList<RatingEntry>)table).Clear());
        Assert.All(before, row => Assert.Equal("Bronze", row.Label));
        Assert.All(points.GetRatingTable(x), row => Assert.Equal(1008, row.Rating));
        var proposal = Propose(leagues, a, b);
        leagues.DeclineProposal(a, proposal.Id);
        Assert.Equal(ProposalStatus.Declined, leagues.GetProposal(b, proposal.Id).Status);
        var other = Propose(points, x, y);
        Assert.Throws<UnauthorizedAccessException>(() => points.DeclineProposal(x, other.Id));
        Assert.Same(caller, Scope);
    }

    [Fact]
    public void ReplacementSystemFailureAndStatisticsFailureLeaveNoPartialPromotion()
    {
        var caller = Scope;
        var attempts = 0;
        var service = Create(() =>
        {
            Ratings.RegisterSystem(() => new Leagues(ImmutableDictionary<string, string>.Empty, _ =>
            {
                if (++attempts == 1) throw new IOException();
            }));
            Func<object[], object> stats = args => attempts == 2 && (string)args[0] == "b"
                ? throw new ArithmeticException()
                : ((PlayerStatistics)args[1]).After((string)args[0], ((BattleResult)args[2]).Outcome);
            Ioc.Resolve<App.ICommand>("IoC.Register", "Participation.Statistics", stats).Execute();
            Matchmaking.RegisterDeclinePolicy((_, _) => false);
        });
        var a = service.Login("a", "pass");
        var b = service.Login("b", "pass");
        var battle = Assign(service, a, b);
        var initial = service.GetRatingTable(a);
        Assert.Throws<IOException>(() => Win(service, battle, a));
        Assert.Equal(initial, service.GetRatingTable(a));
        Assert.Same(caller, Scope);
        Assert.Throws<ArithmeticException>(() => service.RetryResult(battle.GameId));
        Assert.Same(caller, Scope);
        Assert.Equal(initial, service.GetRatingTable(b));
        Assert.Empty(service.GetHistory(a));
        Assert.Equal(default, service.GetStatistics(b));
        var saved = service.RetryResult(battle.GameId);
        Assert.Same(saved, service.RetryResult(battle.GameId));
        Assert.Equal(3, attempts);
        Assert.Equal("Gold", service.GetRatingTable(a)[0].Label);
        Assert.Equal(1, service.GetStatistics(a).Wins);
        var next = Propose(service, a, b);
        Assert.Throws<UnauthorizedAccessException>(() => service.DeclineProposal(a, next.Id));
        Assert.Same(caller, Scope);
    }

    [Fact]
    public void ConfigurationCanReadHistoryAndRejectsAnInvalidSystemBeforeReturning()
    {
        var caller = Scope;
        var service = Create(() =>
        {
            var history = Ioc.Resolve<MatchHistory>("Participation.History");
            Assert.Equal(0, history.Meetings("a", "b"));
        });
        Assert.Null(service.Match());
        Assert.Throws<ArgumentNullException>(() => Create(() => Ratings.RegisterSystem(null!)));
        Assert.Throws<InvalidOperationException>(() => Create(() => Ratings.RegisterSystem(() => null!)));
        Assert.Throws<IOException>(() => Create(() => Ratings.RegisterSystem(() => throw new IOException())));
        Assert.Same(caller, Scope);
    }

    [Fact]
    public void ReentrantLoginCannotBeOverwrittenByAnOlderRatingSnapshot()
    {
        LocalParticipation service = null!;
        service = Create(() => Ratings.RegisterSystem(() =>
            new Leagues(ImmutableDictionary<string, string>.Empty, _ => service.Login("c", "pass"))));
        var a = service.Login("a", "pass");
        var b = service.Login("b", "pass");
        var battle = Assign(service, a, b);
        Assert.Throws<InvalidOperationException>(() => Win(service, battle, a));
        var before = service.GetRatingTable(a);
        Assert.Equal(3, before.Count);
        Assert.All(before, row => Assert.Equal("Bronze", row.Label));
        Assert.Empty(service.GetHistory(a));
        service.RetryResult(battle.GameId);
        var after = service.GetRatingTable(a);
        Assert.Equal(3, after.Count);
        Assert.Equal("Gold", after[0].Label);
        Assert.Single(service.GetHistory(a));
    }

    [Fact]
    public void RegistrationGroupWinAndDrawPublishOrderedSnapshotsOnce()
    {
        var service = Create();
        service.Register("b", "pass");
        var c = service.Login("c", "pass");
        var a = service.Login("a", "pass");
        var before = service.GetRatingTable(a);
        Assert.Equal(new[] { new RatingEntry("a", 1000), new("b", 1000), new("c", 1000) }, before);
        var b = service.Login("b", "pass");
        var game = Assign(service, c, b, a);
        var tick = Win(service, game, c);
        var win = service.GetRatingTable(b);
        Assert.Equal(new[] { new RatingEntry("c", 1020), new("a", 980), new("b", 980) }, win);
        Assert.All(before, row => Assert.Equal(1000, row.Rating));
        Assert.Throws<NotSupportedException>(() => ((IList<RatingEntry>)win).Clear());
        service.RecordResult(game.GameId, tick);
        service.RetryResult(game.GameId);
        Assert.Equal(win, service.GetRatingTable(service.Login("c", "pass")));
        var draw = Assign(service, a, b, c);
        Assert.Equal(BattleOutcome.Draw, service.Advance(draw.GameId).Outcome);
        Assert.Equal(win, service.GetRatingTable(a));
    }

    [Fact]
    public void LossCannotDriveTheRatingBelowZero()
    {
        var service = Create();
        var a = service.Login("a", "pass");
        var b = service.Login("b", "pass");
        for (var i = 0; i < 51; i++) Win(service, Assign(service, a, b), a);
        Assert.Equal(new[] { new RatingEntry("a", 2020), new("b", 0) }, service.GetRatingTable(b));
    }

    [Theory]
    [InlineData(1000, 501, false)]
    [InlineData(1000, 500, true)]
    [InlineData(1000, 499, true)]
    [InlineData(1001, 501, false)]
    [InlineData(0, 0, false)]
    [InlineData(1000, int.MaxValue, false)]
    public void OnlyThePlayerDecidesWhetherToDecline(int own, int rival, bool allowed)
    {
        var caller = Scope;
        var service = Create(() => Ratings.Register((id, _, _) => id == "a" ? own : rival));
        var a = service.Login("a", "pass");
        var b = service.Login("b", "pass");
        service.Advance(Assign(service, a, b).GameId);
        var proposal = Propose(service, a, b);
        Assert.Equal(ProposalStatus.Pending, proposal.Status);
        if (allowed)
        {
            service.DeclineProposal(a, proposal.Id);
            Assert.Equal(ProposalStatus.Declined, service.GetProposal(b, proposal.Id).Status);
        }
        else
        {
            Assert.Throws<UnauthorizedAccessException>(() => service.DeclineProposal(a, proposal.Id));
            Assert.Same(proposal, service.GetProposal(b, proposal.Id));
        }
        Assert.Same(caller, Scope);
    }

    [Fact]
    public void OpenProposalUsesTheLatestPublishedRatingsOnlyInItsOwnService()
    {
        var service = Create(() => Ratings.Register((id, _, _) => id == "a" ? 1000 : 500));
        var other = Create();
        var a = service.Login("a", "pass");
        var b = service.Login("b", "pass");
        var x = other.Login("a", "pass");
        var y = other.Login("b", "pass");
        var game = Assign(service, a, b);
        var neighbor = Assign(other, x, y);
        Assert.Equal(game.Fleets[0].ShipId, neighbor.Fleets[0].ShipId);
        var pending = Propose(service, a, b);
        Assert.Throws<UnauthorizedAccessException>(() => service.DeclineProposal(a, pending.Id));
        Win(service, game, a);
        Win(other, neighbor, x);
        service.DeclineProposal(a, pending.Id);
        Assert.Equal(ProposalStatus.Declined, service.GetProposal(b, pending.Id).Status);
        Assert.Equal(new[] { new RatingEntry("a", 1020), new("b", 980) }, other.GetRatingTable(x));
        var otherProposal = Propose(other, x, y);
        Assert.Throws<UnauthorizedAccessException>(() => other.DeclineProposal(x, otherProposal.Id));
    }

    [Fact]
    public void FailedCalculationKeepsTheWholeSnapshotAndRetryUsesTheInterveningBattle()
    {
        var caller = Scope;
        var fail = true;
        var calls = 0;
        var service = Create(() => Ratings.Register((id, result, previous) =>
        {
            calls++;
            Assert.Equal(2, previous.Count);
            Assert.All(result.Assignment.Fleets, f => Assert.Contains(f.PlayerId, previous.Keys));
            if (id == "b" && fail) throw new IOException();
            return previous["a"] + (id == "a" ? 7 : 3);
        }));
        var a = service.Login("a", "pass");
        var b = service.Login("b", "pass");
        var c = service.Login("c", "pass");
        var first = Assign(service, a, b);
        var next = Assign(service, a, c);
        var before = service.GetRatingTable(a);
        var start = before.Single(row => row.PlayerId == "a").Rating;
        Assert.Throws<IOException>(() => Win(service, first, a));
        Assert.Same(caller, Scope);
        Assert.Equal(before, service.GetRatingTable(b));
        Assert.Empty(service.GetHistory(a));
        Assert.Equal(default, service.GetStatistics(b));
        Assert.Throws<KeyNotFoundException>(() => service.GetResult(a, first.GameId));

        Win(service, next, a);
        fail = false;
        var saved = service.RetryResult(first.GameId);
        Assert.Same(saved, service.RetryResult(first.GameId));
        Assert.Equal(6, calls);
        var scores = service.GetRatingTable(c).ToDictionary(row => row.PlayerId, row => row.Rating);
        Assert.Equal(start + 14, scores["a"]);
        Assert.Equal(start + 10, scores["b"]);
        Assert.Equal(start + 3, scores["c"]);
        Assert.All(before, row => Assert.Equal(start, row.Rating));
        Assert.Equal(2, service.GetStatistics(a).Wins);
        Assert.Single(service.GetHistory(b));
        Assert.Same(caller, Scope);
    }

    [Fact]
    public void IncompleteRatingBatchCannotBePublished()
    {
        var service = Create(() =>
            Ioc.Resolve<App.ICommand>("IoC.Register", "Participation.Rating",
                (object[] _) => new Dictionary<string, int> { ["a"] = 15 }).Execute());
        var a = service.Login("a", "pass");
        var b = service.Login("b", "pass");
        var battle = Assign(service, a, b);
        var before = service.GetRatingTable(a);
        Assert.Throws<InvalidOperationException>(() => Win(service, battle, a));
        Assert.Equal(before, service.GetRatingTable(a));
        Assert.Empty(service.GetHistory(a));
    }

    [Fact]
    public void InvalidStrategyCannotPublishPartialResultsOrChangeAnotherService()
    {
        Assert.Throws<ArgumentNullException>(() => Create(() => Ratings.Register(null!)));
        var service = Create(() => Ratings.Register((id, _, _) => id == "a" ? 81 : -1));
        var a = service.Login("a", "pass");
        var b = service.Login("b", "pass");
        var foreign = Create().Login("a", "pass");
        Assert.Throws<UnauthorizedAccessException>(() => service.GetRatingTable(foreign));
        var before = service.GetRatingTable(a);
        var battle = Assign(service, a, b);
        Assert.Throws<InvalidOperationException>(() => Win(service, battle, a));
        Assert.Equal(before, service.GetRatingTable(b));
        Assert.Empty(service.GetHistory(b));
        Assert.Equal(default, service.GetStatistics(a));
    }

    [Fact]
    public void AWeakerOpponentInAGroupAllowsBothConsentAndDecline()
    {
        var service = Create(() => Ratings.Register((id, _, _) => id == "c" ? 500 : 1000));
        var a = service.Login("a", "pass");
        var b = service.Login("b", "pass");
        var c = service.Login("c", "pass");
        service.Advance(Assign(service, a, b, c).GameId);
        var proposal = Propose(service, a, b, c);
        service.ConfirmProposal(a, proposal.Id);
        Assert.Contains(a.PlayerId, service.GetProposal(c, proposal.Id).ConfirmedPlayers);
        Assert.Throws<UnauthorizedAccessException>(() => service.DeclineProposal(c, proposal.Id));
        service.DeclineProposal(b, proposal.Id);
        Assert.Equal(ProposalStatus.Declined, service.GetProposal(a, proposal.Id).Status);
    }
}
