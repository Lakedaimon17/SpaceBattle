using SpaceBattle.Lib;

namespace SpaceBattle.Tests;

public sealed class AssignmentTests : ScopedTest
{
    private readonly Guid _assignmentId = Guid.NewGuid();
    private readonly Guid _gameId = Guid.NewGuid();
    private static object Scope => Ioc.Resolve<object>("IoC.Scope.Current");
    private static BattleConfiguration Duel => new(2, [new("Victory.LastFleet")]);

    private sealed class Identity : IPlayerIdentity
    {
        public string Register(string login, string password) => throw new NotSupportedException();
        public string Verify(string login, string password) => login;
    }

    private static LocalParticipation Create(Action? configure = null) => new(() =>
    {
        Ioc.Resolve<App.ICommand>("IoC.Register", "Participation.Identity", (object[] _) => new Identity()).Execute();
        configure?.Invoke();
    });

    private static MatchProposal Confirm(LocalParticipation service, BattleConfiguration? configuration = null)
    {
        var rules = configuration ?? Duel;
        var players = Enumerable.Range(1, rules.FleetCount).Select(i => service.Login($"p{i}", "pass")).ToArray();
        foreach (var player in players) Apply(service, player, rules);
        var proposal = Assert.IsType<MatchProposal>(service.Match());
        foreach (var player in players) service.ConfirmProposal(player, proposal.Id);
        return service.GetProposal(players[0], proposal.Id);
    }

    private static BattleApplication Apply(LocalParticipation service, PlayerContext player, BattleConfiguration rules)
    {
        var version = service.UploadProgram(player, "python", "pass");
        return service.SubmitApplication(player, version.Id, rules);
    }

    [Fact]
    public void ConfirmedPlayersGetOneGameWithTheirOriginalVersions()
    {
        var caller = Scope;
        var service = new LocalParticipation();
        service.Register("first", "pass");
        service.Register("second", "pass");
        var first = service.Login("first", "pass");
        var second = service.Login("second", "pass");
        var a = Apply(service, first, Duel);
        var b = Apply(service, second, Duel);
        var proposal = Assert.IsType<MatchProposal>(service.Match());
        service.ConfirmProposal(first, proposal.Id);
        Assert.Throws<InvalidOperationException>(() => service.Assign(_assignmentId, proposal.Id, _gameId));
        Assert.Throws<KeyNotFoundException>(() => service.Games.State(_gameId));
        service.ConfirmProposal(second, proposal.Id);
        service.UploadProgram(first, "python", "pass # v2");

        var assignment = service.Assign(_assignmentId, proposal.Id, _gameId);
        Assert.Equal(_assignmentId, assignment.Id);
        Assert.Equal(proposal.Id, assignment.ProposalId);
        Assert.Equal(_gameId, assignment.GameId);
        Assert.Equal(Duel, assignment.Configuration);
        Assert.Equal(new[] { a.ProgramVersionId, b.ProgramVersionId }, assignment.Fleets.Select(f => f.ProgramVersionId));
        Assert.Equal(new[] { a.Id, b.Id }, assignment.Fleets.Select(f => f.ApplicationId));
        Assert.Equal(new[] { first.PlayerId, second.PlayerId }, assignment.Fleets.Select(f => f.PlayerId));
        Assert.All(assignment.Fleets, f => Assert.Null(f.TankerId));
        Assert.Equal(ProposalStatus.Pending, proposal.Status);
        var assigned = service.GetProposal(first, proposal.Id);
        Assert.Equal(ProposalStatus.Assigned, assigned.Status);
        Assert.All(assigned.Applications, item => Assert.Equal(ApplicationStatus.Assigned, item.Status));
        Assert.All(proposal.Applications, item => Assert.Equal(ApplicationStatus.Active, item.Status));
        Assert.Same(assignment, assigned.Assignment);
        Assert.Equal(ApplicationStatus.Assigned, service.GetApplication(first, a.Id).Status);
        Assert.Equal(ApplicationStatus.Assigned, service.GetApplication(second, b.Id).Status);
        Assert.Null(service.Match());
        Assert.Throws<InvalidOperationException>(() => service.DeclineProposal(first, proposal.Id));

        var state = service.Games.State(_gameId);
        Assert.Equal(0, state.Number);
        Assert.Equal(2, state.Positions.Count);
        var ship = assignment.Fleets[0].ShipId;
        var tick = service.Games.Advance(_gameId, new LocalOrder(second.PlayerId, "Move", ship),
            new LocalOrder(first.PlayerId, "Move", ship));
        Assert.IsType<UnauthorizedAccessException>(Assert.Single(tick.Rejections));
        Assert.NotEqual(state.Positions[ship], tick.Positions[ship]);
        Assert.Same(assignment, service.Assign(_assignmentId, proposal.Id, _gameId));
        Assert.Same(tick, service.Games.State(_gameId));
        Assert.Same(caller, Scope);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithdrawalOrExitBeforeAssignmentInvalidatesTheConfirmedSnapshot(bool exit)
    {
        var service = Create(() => StartingFleets.Register(_ => throw new IOException("Setup must not run.")));
        var proposal = Confirm(service);
        var player = service.Login("p1", "pass");
        if (exit) service.StopParticipation(player);
        else service.WithdrawApplication(player, proposal.Applications[0].Id);

        Assert.Equal(ProposalStatus.Confirmed, proposal.Status);
        Assert.Throws<InvalidOperationException>(() => service.Assign(_assignmentId, proposal.Id, _gameId));
        Assert.Throws<KeyNotFoundException>(() => service.Games.State(_gameId));
        Assert.Equal(ProposalStatus.Cancelled, service.GetProposal(player, proposal.Id).Status);
        Assert.Null(service.GetProposal(player, proposal.Id).Assignment);
        var replacement = Apply(service, player, Duel);
        var next = Assert.IsType<MatchProposal>(service.Match());
        Assert.Equal(new[] { proposal.Applications[1].Id, replacement.Id }, next.Applications.Select(a => a.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WithdrawalOrExitAfterAssignmentPreservesTheGame(bool exit)
    {
        var service = Create();
        var proposal = Confirm(service);
        var player = service.Login("p1", "pass");
        var remaining = Apply(service, player, Duel);
        var assignment = service.Assign(_assignmentId, proposal.Id, _gameId);
        if (exit) service.StopParticipation(player);
        else service.WithdrawApplication(player, proposal.Applications[0].Id);

        Assert.Same(assignment, service.GetProposal(player, proposal.Id).Assignment);
        Assert.Same(assignment, service.Assign(_assignmentId, proposal.Id, _gameId));
        Assert.Equal(ApplicationStatus.Assigned, service.GetApplication(player, proposal.Applications[0].Id).Status);
        Assert.Equal(exit ? ApplicationStatus.Withdrawn : ApplicationStatus.Active,
            service.GetApplication(player, remaining.Id).Status);
        var order = new LocalOrder(player.PlayerId, "Move", assignment.Fleets[0].ShipId);
        Assert.Empty(service.Games.Advance(_gameId, order).Rejections);
        Apply(service, service.Login("p3", "pass"), Duel);
        if (exit) Assert.Null(service.Match());
        else Assert.Contains(remaining, Assert.IsType<MatchProposal>(service.Match()).Applications);
    }

    [Fact]
    public void AssignmentAndGameIdsCannotBeReboundEvenAfterFinish()
    {
        var service = Create();
        var one = Confirm(service);
        var assignment = service.Assign(_assignmentId, one.Id, _gameId);
        var otherId = Guid.NewGuid();
        var otherGame = Guid.NewGuid();
        var two = Confirm(service, new BattleConfiguration(3, [new("Victory.LastFleet"), new("Ammunition")]));
        Assert.Throws<InvalidOperationException>(() => service.Assign(otherId, one.Id, otherGame));
        Assert.Throws<InvalidOperationException>(() => service.Assign(_assignmentId, one.Id, otherGame));
        Assert.Throws<InvalidOperationException>(() => service.Assign(_assignmentId, two.Id, _gameId));
        Assert.Throws<KeyNotFoundException>(() => service.Games.State(otherGame));
        service.Games.Finish(_gameId);
        Assert.Same(assignment, service.Assign(_assignmentId, one.Id, _gameId));
        Assert.Throws<KeyNotFoundException>(() => service.Games.State(_gameId));
        Assert.Throws<InvalidOperationException>(() => service.Assign(otherId, two.Id, _gameId));
        var another = service.Assign(otherId, two.Id, otherGame);
        Assert.Equal(3, another.Fleets.Count);
        Assert.Equal(3, service.Games.State(otherGame).Positions.Count);
    }

    [Fact]
    public void OccupiedGameSurvivesAFailedAttemptAndTheProposalCanBeRetried()
    {
        var caller = Scope;
        var service = Create();
        var proposal = Confirm(service);
        service.Games.Create(_gameId);
        var original = service.Games.State(_gameId);
        Assert.Throws<ArgumentException>(() => service.Assign(_assignmentId, proposal.Id, _gameId));
        Assert.Same(caller, Scope);
        Assert.Same(original, service.Games.State(_gameId));
        Assert.Equal(1, service.Games.Advance(_gameId).Number);
        service.Games.Finish(_gameId);
        var assignment = service.Assign(_assignmentId, proposal.Id, _gameId);
        Assert.Equal(2, service.Games.State(assignment.GameId).Positions.Count);
    }

    [Fact]
    public void ADeclinedProposalCannotLaunchOrTakeTheIdOfTheNextAssignment()
    {
        var service = Create(() => Matchmaking.RegisterDeclinePolicy((_, _) => true));
        var proposal = Confirm(service);
        var first = service.Login("p1", "pass");
        service.DeclineProposal(first, proposal.Id);
        Assert.Throws<InvalidOperationException>(() => service.Assign(_assignmentId, proposal.Id, _gameId));
        Assert.Throws<KeyNotFoundException>(() => service.Games.State(_gameId));
        var third = service.Login("p3", "pass");
        Apply(service, third, Duel);
        var next = Assert.IsType<MatchProposal>(service.Match());
        service.ConfirmProposal(first, next.Id);
        service.ConfirmProposal(third, next.Id);
        var assignment = service.Assign(_assignmentId, next.Id, _gameId);
        Assert.Throws<UnauthorizedAccessException>(() => service.GetProposal(service.Login("p2", "pass"), next.Id));
        Assert.Equal(new[] { "p1", "p3" }, assignment.Fleets.Select(f => f.PlayerId));
    }

    [Fact]
    public void DefaultDuelReportsTheWinningPlayerAndReplayKeepsTheFinishedBattleClosed()
    {
        var service = Create();
        var proposal = Confirm(service);
        var assignment = service.Assign(_assignmentId, proposal.Id, _gameId);
        var shot = new LocalOrder("p1", "Fire", assignment.Fleets[0].ShipId);
        var tick = service.Games.Advance(_gameId, shot);
        Assert.Empty(tick.Rejections);
        for (var step = 0; step < 4 && !tick.Outcome.IsFinished; step++)
            tick = service.Games.Advance(_gameId);
        Assert.Equal("p1", tick.Winner);
        Assert.Same(assignment, service.Assign(_assignmentId, proposal.Id, _gameId));
        Assert.Throws<KeyNotFoundException>(() => service.Games.State(_gameId));
    }

    [Fact]
    public void SetupFailureAfterOneShipUnbindsItAndRetryCreatesJustOneBattle()
    {
        var caller = Scope;
        var attempts = 0;
        var ship = new Dictionary<string, object> { ["Position"] = new Vector(0, 0) };
        var service = Create(() => StartingFleets.Register(assignment =>
        {
            if (++attempts == 1)
            {
                Ioc.Resolve<ICommand>("Game.Registry.Add", assignment.Fleets[0].ShipId, ship).Execute();
                throw new IOException("Failed after first ship.");
            }
            StartingFleets.Configure(assignment);
        }));
        var proposal = Confirm(service);
        var player = service.Login("p1", "pass");
        Assert.Throws<IOException>(() => service.Assign(_assignmentId, proposal.Id, _gameId));
        Assert.Same(caller, Scope);
        Assert.Throws<KeyNotFoundException>(() => service.Games.State(_gameId));
        Assert.Equal(proposal, service.GetProposal(player, proposal.Id));
        Assert.Equal(ApplicationStatus.Active, service.GetApplication(player, proposal.Applications[0].Id).Status);

        var neighbor = Guid.NewGuid();
        service.Games.Create(neighbor, () => Ioc.Resolve<ICommand>("Game.Registry.Add", Guid.NewGuid(), ship).Execute());
        var assigned = service.Assign(_assignmentId, proposal.Id, _gameId);
        Assert.Same(assigned, service.Assign(_assignmentId, proposal.Id, _gameId));
        Assert.Equal(2, attempts);
        Assert.Equal(2, service.Games.State(_gameId).Positions.Count);
        Assert.Single(service.Games.Advance(neighbor).Positions);
    }

    [Fact]
    public async Task WithdrawalDuringSetupPreventsPublicationAndReleasesOnlyThisGame()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        IDictionary<string, object> firstShip = null!;
        var service = Create(() => StartingFleets.Register(assignment =>
        {
            StartingFleets.Configure(assignment);
            firstShip = Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", assignment.Fleets[0].ShipId);
            ready.SetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        }));
        var neighbor = Guid.NewGuid();
        service.Games.Create(neighbor);
        var proposal = Confirm(service);
        var player = service.Login("p1", "pass");
        var attempt = Task.Run(() =>
        {
            var caller = Scope;
            Assert.Throws<InvalidOperationException>(() => service.Assign(_assignmentId, proposal.Id, _gameId));
            Assert.Same(caller, Scope);
        });
        try
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(service.GetProposal(player, proposal.Id).Assignment);
            Assert.Null(service.Match());
            service.WithdrawApplication(player, proposal.Applications[0].Id);
        }
        finally { resume.Set(); }
        await attempt;
        Assert.Equal(ProposalStatus.Cancelled, service.GetProposal(player, proposal.Id).Status);
        Assert.Equal(ApplicationStatus.Withdrawn, service.GetApplication(player, proposal.Applications[0].Id).Status);
        Assert.Throws<KeyNotFoundException>(() => service.Games.State(_gameId));
        Assert.Equal(1, service.Games.Advance(neighbor).Number);
        service.Games.Create(_gameId, () => Ioc.Resolve<ICommand>("Game.Registry.Add", Guid.NewGuid(), firstShip).Execute());
        Assert.Single(service.Games.State(_gameId).Positions);
    }

    [Fact]
    public async Task SimultaneousRetriesShareTheResultAndNestedCreationCannotConsumeTheProposal()
    {
        LocalParticipation service = null!;
        int attempts = 0;
        service = Create(() => StartingFleets.Register(assignment =>
        {
            Interlocked.Increment(ref attempts);
            Assert.Throws<InvalidOperationException>(() => service.Assign(Guid.NewGuid(), assignment.ProposalId, Guid.NewGuid()));
            StartingFleets.Configure(assignment);
        }));
        var proposal = Confirm(service);
        var retries = Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => service.Assign(_assignmentId, proposal.Id, _gameId)));
        var results = await Task.WhenAll(retries);
        Assert.All(results, item => Assert.Same(results[0], item));
        Assert.Equal(1, attempts);
        Assert.Equal(2, service.Games.State(_gameId).Positions.Count);
    }

    [Fact]
    public void SetupErrorKeepsAConcurrentExitAndReleasesTheOtherApplication()
    {
        LocalParticipation service = null!;
        service = Create(() => StartingFleets.Register(assignment =>
        {
            StartingFleets.Configure(assignment);
            service.StopParticipation(service.Login("p1", "pass"));
            throw new IOException("Setup failed after exit.");
        }));
        var proposal = Confirm(service);
        Assert.Throws<IOException>(() => service.Assign(_assignmentId, proposal.Id, _gameId));
        Assert.Throws<KeyNotFoundException>(() => service.Games.State(_gameId));
        Assert.Throws<InvalidOperationException>(() => service.Assign(_assignmentId, proposal.Id, _gameId));
        Apply(service, service.Login("p3", "pass"), Duel);
        var next = Assert.IsType<MatchProposal>(service.Match());
        Assert.Equal(new[] { "p2", "p3" }, next.Applications.Select(a => a.PlayerId));
    }

    [Fact]
    public void AgreedModulesConfigureBothShipsAndEnforceTheFuelAndAmmunitionLimits()
    {
        var service = Create();
        var rules = new BattleConfiguration(2, [
            new("Victory.LastFleet"), new("ComputedVelocity"), new("Ammunition"),
            new("FuelMovement", ("Cost", "02")), new("Meteorites", ("Count", "1")),
            new("Refueling", ("Capacity", "4"), ("MaxDistance", "1"), ("MaxAmount", "2"))
        ]);
        var proposal = Confirm(service, rules);
        var assignment = service.Assign(_assignmentId, proposal.Id, _gameId);
        var fleet = assignment.Fleets[0];
        var ship = fleet.ShipId;
        var tanker = Assert.IsType<Guid>(fleet.TankerId);
        Assert.Equal("2", assignment.Configuration.Rules.Single(r => r.Name == "FuelMovement").Parameters["Cost"]);
        Assert.Equal(4, service.Games.State(_gameId).Positions.Count);
        var first = service.Games.Advance(_gameId, new LocalOrder("p1", "Refuel", tanker, ship, 2),
            new LocalOrder("p1", "Rotate", ship), new LocalOrder("p1", "Move", ship));
        Assert.Empty(first.Rejections);
        Assert.Equal(new Vector(1, 1), first.Positions[ship]);
        var second = service.Games.Advance(_gameId, new LocalOrder("p1", "Move", ship));
        Assert.Empty(second.Rejections);
        Assert.Equal(5, second.Positions.Count);
        Assert.Equal(new Vector(2, 2), second.Positions[ship]);
        var third = service.Games.Advance(_gameId, new LocalOrder("p1", "Move", ship));
        Assert.Equal(OrderStatus.Rejected, Assert.Single(third.Orders).Status);
        Assert.Equal(second.Positions[ship], third.Positions[ship]);
        var volley = service.Games.Advance(_gameId, Enumerable.Repeat(new LocalOrder("p1", "Fire", ship), 4).ToArray());
        Assert.Equal(new[] { OrderStatus.Executed, OrderStatus.Executed, OrderStatus.Executed, OrderStatus.Rejected },
            volley.Orders.Select(order => order.Status));
    }

    [Fact]
    public void AnIndependentVictoryRuleSeesTheRosterOnlyInItsOwnGame()
    {
        var caller = Scope;
        var service = Create(() => BattleRules.Register("Victory.FirstMove", _ => () =>
        {
            Func<object[], object> evaluate = args =>
            {
                var change = (BattleChange)args[0];
                var roster = Ioc.Resolve<IReadOnlyDictionary<string, string>>("Battle.Roster");
                var ship = Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", change.ObjectId!.Value);
                var owner = roster[(string)ship["Fleet"]];
                Assert.Equal(owner, ship["Owner"]);
                return BattleOutcome.Victory(owner);
            };
            Ioc.Resolve<App.ICommand>("IoC.Register", "Battle.Evaluate", evaluate).Execute();
        }));
        var first = Confirm(service);
        var a = service.Assign(_assignmentId, first.Id, _gameId);
        var second = Confirm(service, new BattleConfiguration(3, [new("Victory.FirstMove")]));
        var b = service.Assign(Guid.NewGuid(), second.Id, Guid.NewGuid());
        var ship = a.Fleets[0].ShipId;
        Assert.Equal(ship, b.Fleets[0].ShipId);
        var order = new LocalOrder("p1", "Move", ship);
        var tick = service.Games.Advance(a.GameId, order);
        Assert.False(tick.Outcome.IsFinished);
        Assert.Equal(new Vector(0, 0), service.Games.State(b.GameId).Positions[ship]);
        Assert.Equal("p1", service.Games.Advance(b.GameId, order).Winner);
        Assert.Throws<KeyNotFoundException>(() => service.Games.State(b.GameId));
        Assert.Same(tick, service.Games.State(a.GameId));
        Assert.Equal(new Vector(2, 0), service.Games.Advance(a.GameId, order).Positions[ship]);
        Assert.Same(caller, Scope);
    }
}
