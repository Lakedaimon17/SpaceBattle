using SpaceBattle.Lib;

namespace SpaceBattle.Tests;

public sealed class BattleResultTests : ScopedTest
{
    private static object Scope => Ioc.Resolve<object>("IoC.Scope.Current");
    private static BattleConfiguration Duel => new(2, [new("Victory.LastFleet")]);

    private static void Apply(LocalParticipation service, PlayerContext player, BattleConfiguration rules)
    {
        var version = service.UploadProgram(player, "python", "pass");
        service.SubmitApplication(player, version.Id, rules);
    }

    private static BattleAssignment Assign(LocalParticipation service, BattleConfiguration rules,
        params PlayerContext[] players)
    {
        foreach (var player in players) Apply(service, player, rules);
        var proposal = Assert.IsType<MatchProposal>(service.Match());
        foreach (var player in players) service.ConfirmProposal(player, proposal.Id);
        return service.Assign(Guid.NewGuid(), proposal.Id, Guid.NewGuid());
    }

    [Fact]
    public void FinalShotPublishesOneVictoryAndOneLossAndChangesTheNextMatch()
    {
        var caller = Scope;
        var service = new LocalParticipation();
        foreach (var login in new[] { "a", "b", "c" }) service.Register(login, "pass");
        var a = service.Login("a", "pass");
        var b = service.Login("b", "pass");
        var c = service.Login("c", "pass");
        var battle = Assign(service, Duel, a, b);
        var id = battle.GameId;
        var initial = service.GetHistory(a);
        var tick = service.Advance(id, new PlayerOrder(a, "Fire", battle.Fleets[0].ShipId));
        Assert.False(tick.Outcome.IsFinished);
        Assert.Throws<InvalidOperationException>(() => service.RecordResult(id, tick));
        Assert.Empty(service.GetHistory(a));
        Assert.Equal(default, service.GetStatistics(a));
        for (var step = 0; step < 4 && !tick.Outcome.IsFinished; step++)
            tick = service.Advance(id);

        Assert.Equal(a.PlayerId, tick.Winner);
        Assert.Throws<KeyNotFoundException>(() => service.Games.State(id));
        var result = service.GetResult(a, id);
        Assert.Same(battle, result.Assignment);
        Assert.Equal(tick.Number, result.TickNumber);
        Assert.Equal(tick.Outcome, result.Outcome);
        Assert.Same(result, service.RecordResult(id, tick));
        Assert.Same(result, service.RetryResult(id));
        Assert.Same(result, service.GetResult(b, id));
        Assert.Throws<UnauthorizedAccessException>(() => service.GetResult(c, id));
        Assert.Empty(initial);
        Assert.Same(result, Assert.Single(service.GetHistory(a)));
        Assert.Same(result, Assert.Single(service.GetHistory(b)));
        Assert.Empty(service.GetHistory(c));
        Assert.Equal(new PlayerStatistics(1, 0, 0), service.GetStatistics(a));
        Assert.Equal(new PlayerStatistics(0, 1, 0), service.GetStatistics(b));
        Assert.Equal(1, service.GetStatistics(b).Played);
        Assert.Equal(new[] { new RatingEntry(a.PlayerId, 1020), new(c.PlayerId, 1000), new(b.PlayerId, 980) },
            service.GetRatingTable(c));
        foreach (var player in new[] { a, b, c }) Apply(service, player, Duel);
        var proposal = Assert.IsType<MatchProposal>(service.Match());
        Assert.Equal(new[] { a.PlayerId, c.PlayerId }, proposal.Applications.Select(item => item.PlayerId));
        Assert.Same(caller, Scope);
    }

    private sealed class Identity : IPlayerIdentity
    {
        public string Register(string login, string password) => throw new NotSupportedException();
        public string Verify(string login, string password) => login;
    }

    private sealed class ObserveMatches : IMatchStrategy
    {
        public MatchHistory Last { get; private set; } = new();

        public MatchCandidate? Select(IReadOnlyList<BattleApplication> applications, MatchHistory history)
        {
            Last = history;
            if (applications.Count == 0) return null;
            return new MatchCandidate(applications.Select(item => item.Id), applications[0].Configurations[0]);
        }
    }

    private static void Register(string key, Func<object[], object> factory) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", key, factory).Execute();

    private static LocalParticipation Create(Action? configure = null) => new(() =>
    {
        Register("Participation.Identity", _ => new Identity());
        BattleRules.Register("Victory.Draw", _ => () => Register("Battle.Evaluate", _ => BattleOutcome.Draw));
        BattleRules.Register("Victory.Mover", _ => () => Register("Battle.Evaluate", args =>
            args[0] is BattleChange { Kind: BattleChangeKind.Order, Action: "Move", Participant: string player }
                ? BattleOutcome.Victory(player) : BattleOutcome.InProgress));
        configure?.Invoke();
    });

    private static BattleConfiguration Draw(int count = 2) => new(count, [new("Victory.Draw")]);
    private static BattleConfiguration Mover => new(2, [new("Victory.Mover")]);

    private static TickResult Move(LocalParticipation service, BattleAssignment battle, PlayerContext player) =>
        service.Advance(battle.GameId, new PlayerOrder(player, "Move", battle.Fleets[0].ShipId));

    [Fact]
    public void TrustedHostDrawCountsEveryPairOnceAndPreservesPreviousHistorySnapshots()
    {
        var matches = new ObserveMatches();
        var service = Create(() => Matchmaking.Register(matches));
        var a = service.Login("a", "pass");
        var b = service.Login("b", "pass");
        var c = service.Login("c", "pass");
        var battle = Assign(service, Draw(3), a, b, c);
        var before = matches.Last;
        var tick = service.Games.Advance(battle.GameId, new LocalOrder("a", "Move", battle.Fleets[0].ShipId));
        var result = service.GetResult(c, battle.GameId);
        Assert.Equal(BattleOutcome.Draw, result.Outcome);
        Assert.Null(result.Outcome.Winner);
        Assert.Equal(Draw(3), result.Assignment.Configuration);
        Assert.Equal(battle.GameId, result.GameId);
        Assert.Same(result, service.RecordResult(battle.GameId, tick));
        Assert.Same(result, service.RetryResult(battle.GameId));
        foreach (var player in new[] { a, b, c })
        {
            Assert.Equal(new PlayerStatistics(0, 0, 1), service.GetStatistics(player));
            Assert.Same(result, Assert.Single(service.GetHistory(player)));
        }
        Assert.Null(service.Match());
        var after = matches.Last;
        Assert.Equal(0, before.Meetings("a", "b"));
        Assert.Equal(1, after.Meetings("b", "a"));
        Assert.Equal(1, after.Meetings("c", "a"));
        Assert.Equal(1, after.Meetings("b", "c"));
        Assert.Equal(0, after.Meetings("b", "b"));

        var next = Assign(service, Mover, b, a);
        Move(service, next, b);
        Assert.Null(service.Match());
        Assert.Equal(1, after.Meetings("b", "a"));
        Assert.Equal(2, matches.Last.Meetings("a", "b"));
        Assert.Equal(1, matches.Last.Meetings("c", "a"));
        Assert.Equal(new PlayerStatistics(1, 0, 1), service.GetStatistics(b));
        Assert.Equal(new PlayerStatistics(0, 1, 1), service.GetStatistics(a));
        Assert.Equal(new[] { battle.GameId, next.GameId }, service.GetHistory(a).Select(r => r.GameId));
    }

    [Fact]
    public void ConflictingOutcomeOrTickAndUnknownGameDoNotChangePublishedResults()
    {
        var caller = Scope;
        var service = Create();
        var a = service.Login("a", "pass");
        var b = service.Login("b", "pass");
        var win = Assign(service, Mover, a, b);
        var draw = Assign(service, Draw(), a, b);
        var late = Assign(service, Mover, a, b);
        var first = Move(service, win, a);
        var saved = service.GetResult(a, win.GameId);
        Assert.Throws<KeyNotFoundException>(() => service.RecordResult(draw.GameId, first));
        Assert.Throws<KeyNotFoundException>(() => service.RecordResult(Guid.NewGuid(), first));
        var second = Move(service, draw, a);
        Assert.False(service.Advance(late.GameId).Outcome.IsFinished);
        var third = Move(service, late, a);
        Assert.Equal(first.Number, second.Number);
        Assert.Equal(first.Outcome, third.Outcome);
        Assert.NotEqual(first.Number, third.Number);
        Assert.Throws<InvalidOperationException>(() => service.RecordResult(win.GameId, second));
        Assert.Throws<InvalidOperationException>(() => service.RecordResult(win.GameId, third));
        Assert.Same(saved, service.GetResult(a, win.GameId));
        Assert.Equal(new PlayerStatistics(2, 0, 1), service.GetStatistics(a));
        Assert.Equal(new PlayerStatistics(0, 2, 1), service.GetStatistics(b));
        Assert.Equal(3, service.GetHistory(b).Count);
        Assert.Same(caller, Scope);
    }

    [Fact]
    public void SecondPlayerFailureLeavesNoPartialPublicationAndNeighborFinishesBeforeRetry()
    {
        var caller = Scope;
        var matches = new ObserveMatches();
        var fail = true;
        var updates = new List<string>();
        LocalParticipation service = null!;
        PlayerContext a = null!;
        service = Create(() =>
        {
            var owner = Scope;
            Matchmaking.Register(matches);
            Register("Participation.Statistics", args =>
            {
                Assert.Same(owner, Scope);
                var id = (string)args[0];
                var result = (BattleResult)args[2];
                updates.Add(id);
                if (id == "b" && fail)
                {
                    Assert.Throws<KeyNotFoundException>(() => service.Games.State(result.GameId));
                    Assert.Throws<KeyNotFoundException>(() => service.GetResult(a, result.GameId));
                    Assert.DoesNotContain(service.GetHistory(a), item => item.GameId == result.GameId);
                    Assert.Equal(0, service.GetStatistics(a).Wins);
                    throw new IOException("Second player failed.");
                }
                return ((PlayerStatistics)args[1]).After(id, result.Outcome);
            });
        });
        a = service.Login("a", "pass");
        var b = service.Login("b", "pass");
        var c = service.Login("c", "pass");
        var battle = Assign(service, Mover, a, b);
        var neighbor = Assign(service, Draw(), a, c);
        Assert.Equal(battle.Fleets[0].ShipId, neighbor.Fleets[0].ShipId);
        var initial = service.Games.State(neighbor.GameId);
        service.StopParticipation(a);
        Assert.Throws<IOException>(() => Move(service, battle, a));
        Assert.Same(caller, Scope);
        Assert.Equal(new[] { "a", "b" }, updates);
        Assert.Throws<KeyNotFoundException>(() => service.Advance(battle.GameId));
        Assert.Empty(service.GetHistory(b));
        Assert.Equal(default, service.GetStatistics(b));
        Assert.Null(service.Match());
        Assert.Equal(0, matches.Last.Meetings("a", "b"));
        Assert.Same(initial, service.Games.State(neighbor.GameId));

        var other = Move(service, neighbor, a);
        Assert.Equal(BattleOutcome.Draw, other.Outcome);
        Assert.Throws<InvalidOperationException>(() => service.RecordResult(battle.GameId, other));
        Assert.Throws<IOException>(() => service.RetryResult(battle.GameId));
        Assert.Same(caller, Scope);
        fail = false;
        var saved = service.RetryResult(battle.GameId);
        Assert.Equal(BattleOutcome.Victory("a"), saved.Outcome);
        Assert.Same(battle, saved.Assignment);
        Assert.Same(saved, service.GetResult(b, battle.GameId));
        Assert.Same(saved, service.RetryResult(battle.GameId));
        Assert.Equal(8, updates.Count);
        Assert.Equal(new PlayerStatistics(1, 0, 1), service.GetStatistics(a));
        Assert.Equal(new PlayerStatistics(0, 1, 0), service.GetStatistics(b));
        Assert.Equal(new PlayerStatistics(0, 0, 1), service.GetStatistics(c));
        Assert.Equal(2, service.GetHistory(a).Count);
        Assert.Null(service.Match());
        Assert.Equal(1, matches.Last.Meetings("a", "b"));
        Assert.Equal(1, matches.Last.Meetings("a", "c"));
        Assert.Same(caller, Scope);
    }

    [Fact]
    public void WinnerOutsideTheAssignmentIsNeverPublished()
    {
        var caller = Scope;
        var service = Create(() => BattleRules.Register("Victory.Invalid", _ => () =>
            Register("Battle.Evaluate", _ => BattleOutcome.Victory("outsider"))));
        var a = service.Login("a", "pass");
        var b = service.Login("b", "pass");
        var battle = Assign(service, new(2, [new("Victory.Invalid")]), a, b);
        Assert.Throws<InvalidOperationException>(() => Move(service, battle, a));
        Assert.Throws<KeyNotFoundException>(() => service.RetryResult(battle.GameId));
        Assert.Throws<KeyNotFoundException>(() => service.GetResult(a, battle.GameId));
        Assert.Empty(service.GetHistory(b));
        Assert.Equal(default, service.GetStatistics(a));
        Assert.Throws<InvalidOperationException>(() => new PlayerStatistics().After("a", BattleOutcome.InProgress));
        Assert.Same(caller, Scope);
    }

    [Fact]
    public void ForeignContextAndManualReplacementCannotInheritOrOverwriteTheResult()
    {
        var service = Create();
        var a = service.Login("a", "pass");
        var b = service.Login("b", "pass");
        var battle = Assign(service, Draw(), a, b);
        var id = battle.GameId;
        var tick = Move(service, battle, a);
        var saved = service.GetResult(a, id);
        var other = Create();
        var foreign = other.Login("a", "pass");
        Assert.Throws<UnauthorizedAccessException>(() => service.GetStatistics(foreign));
        Assert.Throws<UnauthorizedAccessException>(() => service.GetHistory(foreign));
        Assert.Throws<UnauthorizedAccessException>(() => service.GetResult(foreign, id));
        Assert.Empty(other.GetHistory(foreign));
        Assert.Throws<KeyNotFoundException>(() => other.RecordResult(id, tick));
        service.Games.Create(id, () =>
        {
            StartingFleets.Configure(battle);
            Register("Battle.Evaluate", _ => BattleOutcome.Victory("b"));
        });
        var replacement = service.Games.Advance(id, new LocalOrder("b", "Move", battle.Fleets[1].ShipId));
        Assert.Equal("b", replacement.Winner);
        Assert.Same(saved, service.GetResult(b, id));
        Assert.Equal(new PlayerStatistics(0, 0, 1), service.GetStatistics(a));
        Assert.Single(service.GetHistory(b));
    }

    [Fact]
    public async Task ConcurrentRetriesPublishOnceAndNestedRetryCannotOverwriteTheSnapshot()
    {
        LocalParticipation service = null!;
        var attempts = 0;
        service = Create(() => Register("Participation.Statistics", args =>
        {
            var result = (BattleResult)args[2];
            if (++attempts == 1) service.RetryResult(result.GameId);
            return ((PlayerStatistics)args[1]).After((string)args[0], result.Outcome);
        }));
        var a = service.Login("a", "pass");
        var b = service.Login("b", "pass");
        var battle = Assign(service, Draw(), a, b);
        Assert.Throws<InvalidOperationException>(() => Move(service, battle, a));
        Assert.Empty(service.GetHistory(a));
        var deliveries = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => service.RetryResult(battle.GameId))));
        var published = Assert.Single(service.GetHistory(b));
        Assert.All(deliveries, result => Assert.Same(published, result));
        Assert.Equal(3, attempts);
        Assert.Equal(new PlayerStatistics(0, 0, 1), service.GetStatistics(a));
    }
}
