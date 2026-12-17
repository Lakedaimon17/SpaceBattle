using SpaceBattle.Lib;

namespace SpaceBattle.Tests;

public sealed class ApplicationTests : ScopedTest
{
    private static object Scope => Ioc.Resolve<object>("IoC.Scope.Current");
    private static readonly RuleDescriptor Victory = new("Victory.LastFleet");
    private static RuleDescriptor Fuel(string cost) => new("FuelMovement", ("Cost", cost));
    private static BattleConfiguration Duel(params RuleDescriptor[] rules) => new(2, [Victory, .. rules]);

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

    [Fact]
    public void SeparateApplicationsPinTheChosenVersionAcrossUploadsAndLogins()
    {
        var caller = Scope;
        var service = new LocalParticipation();
        var id = service.Register("pilot", "pass");
        var pilot = service.Login("pilot", "pass");
        var first = service.UploadProgram(pilot, "python", "pass");
        var a = service.SubmitApplication(pilot, first.Id, Duel(), new BattleConfiguration(3, [Victory]));
        var next = service.UploadProgram(pilot, "javascript", "void 0;");
        var b = service.SubmitApplication(pilot, next.Id, Duel());
        var again = service.Login("pilot", "pass");
        Assert.NotEqual(Guid.Empty, a.Id);
        Assert.NotEqual(a.Id, b.Id);
        Assert.Equal(id, a.PlayerId);
        Assert.Equal(first.Id, service.GetApplication(again, a.Id).ProgramVersionId);
        Assert.Equal(next.Id, service.GetApplication(again, b.Id).ProgramVersionId);
        Assert.Equal(new[] { 2, 3 }, a.Configurations.Select(c => c.FleetCount));
        Assert.Equal(2, service.GetApplications(again).Count);

        service.WithdrawApplication(again, a.Id);
        service.WithdrawApplication(pilot, a.Id);
        Assert.Equal(ApplicationStatus.Active, a.Status);
        Assert.Equal(ApplicationStatus.Withdrawn, service.GetApplication(pilot, a.Id).Status);
        Assert.Equal(ApplicationStatus.Active, service.GetApplication(pilot, b.Id).Status);
        Assert.Same(caller, Scope);
    }

    [Fact]
    public void OnlyTheOwnerCanSubmitReadOrWithdraw()
    {
        var service = Create();
        var a = service.Login("a", "pass");
        var b = service.Login("b", "pass");
        var version = service.UploadProgram(a, "python", "pass");
        var application = service.SubmitApplication(a, version.Id, Duel());
        Assert.Throws<UnauthorizedAccessException>(() => service.SubmitApplication(b, version.Id, Duel()));
        Assert.Throws<UnauthorizedAccessException>(() => service.GetApplication(b, application.Id));
        Assert.Throws<UnauthorizedAccessException>(() => service.WithdrawApplication(b, application.Id));
        Assert.Throws<KeyNotFoundException>(() => service.SubmitApplication(b, Guid.Empty, Duel()));
        Assert.Throws<KeyNotFoundException>(() => service.GetApplication(b, Guid.Empty));
        Assert.Throws<KeyNotFoundException>(() => service.WithdrawApplication(a, Guid.Empty));
        Assert.Empty(service.GetApplications(b));
        Assert.Equal(ApplicationStatus.Active, service.GetApplication(a, application.Id).Status);

        var foreign = Create().Login("a", "pass");
        Assert.Throws<UnauthorizedAccessException>(() => service.SubmitApplication(foreign, version.Id, Duel()));
        Assert.Throws<UnauthorizedAccessException>(() => service.GetApplication(foreign, application.Id));
        Assert.Throws<UnauthorizedAccessException>(() => service.GetApplications(foreign));
        Assert.Throws<UnauthorizedAccessException>(() => service.WithdrawApplication(foreign, application.Id));
        Assert.Throws<UnauthorizedAccessException>(() => service.StopParticipation(foreign));
        Assert.Equal(ApplicationStatus.Active, Assert.Single(service.GetApplications(a)).Status);
    }

    [Fact]
    public void StoppingWithdrawsAllRemainingApplicationsAndOnlyANewRequestCanReenter()
    {
        var service = Create();
        var a = service.Login("a", "pass");
        var b = service.Login("b", "pass");
        var version = service.UploadProgram(a, "python", "pass");
        var other = service.UploadProgram(b, "python", "pass");
        var previous = service.SubmitApplication(a, version.Id, Duel());
        service.WithdrawApplication(a, previous.Id);
        service.SubmitApplication(a, version.Id, Duel(Fuel("1")));
        service.SubmitApplication(a, version.Id, Duel(Fuel("2")));
        var stillActive = service.SubmitApplication(b, other.Id, Duel());

        service.StopParticipation(a);
        service.StopParticipation(a);
        var stopped = service.GetApplications(a);
        Assert.Equal(3, stopped.Count);
        Assert.All(stopped, item => Assert.Equal(ApplicationStatus.Withdrawn, item.Status));
        Assert.Equal(ApplicationStatus.Active, service.GetApplication(b, stillActive.Id).Status);
        var again = service.SubmitApplication(a, version.Id, Duel());
        Assert.Equal(again.Id, Assert.Single(service.GetApplications(a), item => item.Status == ApplicationStatus.Active).Id);
        Assert.DoesNotContain(stopped, item => item.Id == again.Id);
        Assert.Equal(4, service.GetApplications(a).Count);
    }

    [Fact]
    public void SubmittedCollectionsAndRuleParametersAreImmutableSnapshots()
    {
        var service = Create();
        var player = service.Login("a", "pass");
        var version = service.UploadProgram(player, "python", "pass");
        (string, string)[] parameters = [("Cost", "2")];
        RuleDescriptor[] rules = [Victory, new("FuelMovement", parameters)];
        BattleConfiguration[] choices = [new(2, rules)];
        parameters[0] = ("Cost", "3");
        rules[1] = Fuel("4");
        var application = service.SubmitApplication(player, version.Id, choices);
        choices[0] = Duel();
        var saved = service.GetApplication(player, application.Id);
        var selected = Assert.Single(saved.Configurations);
        var fuel = Assert.Single(selected.Rules, r => r.Name == "FuelMovement");
        Assert.Equal("2", fuel.Parameters["Cost"]);
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, string>)fuel.Parameters)["Cost"] = "9");
        Assert.Throws<NotSupportedException>(() => ((IList<RuleDescriptor>)selected.Rules).Clear());
        Assert.Throws<NotSupportedException>(() => ((IList<BattleConfiguration>)saved.Configurations).Clear());
        Assert.Equal(Duel(Fuel("2")), Assert.Single(service.GetApplication(player, saved.Id).Configurations));
    }

    [Fact]
    public void EqualityUsesFleetCountVictoryAndNormalizedParametersInAnyOrder()
    {
        var service = Create();
        var player = service.Login("a", "pass");
        var version = service.UploadProgram(player, "python", "pass");
        var transfer = new RuleDescriptor("Refueling", ("Capacity", "6"), ("MaxDistance", "2"), ("MaxAmount", "2"));
        var reverse = new RuleDescriptor("Refueling", ("MaxAmount", "2"), ("MaxDistance", "2"), ("Capacity", "6"));
        Assert.Equal(transfer, reverse);
        Assert.Equal(transfer.GetHashCode(), reverse.GetHashCode());
        Assert.False(transfer.Equals(null));
        Assert.NotEqual(transfer, Victory);
        Assert.NotEqual(Fuel("1"), Fuel("2"));
        var raw = new BattleConfiguration(2, [new("Refueling", ("MaxAmount", "2"),
            ("Capacity", "06"), ("MaxDistance", "2.0")), Fuel("02"), Victory]);
        var normal = Assert.Single(service.SubmitApplication(player, version.Id, raw).Configurations);
        var same = Duel(Fuel("2"), transfer);
        Assert.Equal(same, normal);
        Assert.Contains(same, new HashSet<BattleConfiguration> { normal });
        Assert.False(normal.Equals(null));
        Assert.NotEqual(new BattleConfiguration(3, normal.Rules), normal);
        Assert.NotEqual(new BattleConfiguration(2, [new("Victory.Flag"), transfer, Fuel("2")]), normal);
        Assert.NotEqual(Duel(Fuel("3"), transfer), normal);
        Assert.NotEqual(Duel(Fuel("2")), normal);
    }

    [Fact]
    public void EquivalentZeroDistancesProduceOneConfiguration()
    {
        var service = Create();
        BattleConfiguration Transfer(string distance) =>
            service.PrepareConfiguration(Duel(new RuleDescriptor("Refueling", ("Capacity", "1"),
                ("MaxAmount", "1"), ("MaxDistance", distance)))).Configuration;
        Assert.Equal(Transfer("0"), Transfer("-0.0"));
    }

    [Fact]
    public void ReadingAValidatedParameterAgainPreservesItsCanonicalValue()
    {
        var service = Create(() => BattleRules.Register("Boost", p =>
        {
            var factor = p.Integer("Factor", 1);
            Assert.Equal(2, factor);
            Assert.Equal("2", p["Factor"]);
            return () => { };
        }));
        var choice = Duel(new RuleDescriptor("Boost", ("Factor", "02")));
        var prepared = service.PrepareConfiguration(choice);
        Assert.Equal(Duel(new RuleDescriptor("Boost", ("Factor", "2"))), prepared.Configuration);
    }

    [Fact]
    public void MalformedDescriptorsAndConflictingVictoryRulesAreRejected()
    {
        Assert.ThrowsAny<ArgumentException>(() => new RuleDescriptor(" "));
        Assert.ThrowsAny<ArgumentException>(() => new RuleDescriptor("X", ("", "value")));
        Assert.ThrowsAny<ArgumentException>(() => new RuleDescriptor("X", ("key", " ")));
        Assert.ThrowsAny<ArgumentException>(() => new RuleDescriptor("X", ("key", "1"), ("key", "2")));
        Assert.ThrowsAny<ArgumentException>(() => new RuleDescriptor("X", null!));
        Assert.ThrowsAny<ArgumentException>(() => new BattleConfiguration(1, [Victory]));
        Assert.ThrowsAny<ArgumentException>(() => new BattleConfiguration(2, null!));
        Assert.ThrowsAny<ArgumentException>(() => new BattleConfiguration(2, [null!]));
        Assert.ThrowsAny<ArgumentException>(() => new BattleConfiguration(2, []));
        Assert.ThrowsAny<ArgumentException>(() => new BattleConfiguration(2, [Fuel("2")]));
        Assert.ThrowsAny<ArgumentException>(() => Duel(new RuleDescriptor("Victory.Flag")));
        Assert.ThrowsAny<ArgumentException>(() => Duel(Fuel("1"), Fuel("2")));
    }

    [Fact]
    public void InvalidAlternativeCannotPublishAPartialRequestOrChangeAnotherOne()
    {
        var caller = Scope;
        var service = Create();
        var player = service.Login("a", "pass");
        var version = service.UploadProgram(player, "python", "pass");
        var first = service.SubmitApplication(player, version.Id, Duel());
        void Reject(params BattleConfiguration[] choices)
        {
            Assert.ThrowsAny<ArgumentException>(() => service.SubmitApplication(player, version.Id, choices));
            Assert.Equal(first.Id, Assert.Single(service.GetApplications(player)).Id);
            Assert.Same(caller, Scope);
        }
        Reject();
        Reject(null!);
        Reject(Duel(), null!);
        Reject(Duel(), Duel(new RuleDescriptor("Unknown")));
        Reject(Duel(new RuleDescriptor("Ammunition", ("extra", "1"))));
        Reject(Duel(new RuleDescriptor("FuelMovement")));
        Reject(Duel(Fuel("-1")));
        Reject(Duel(Fuel("2147483648")));
        Reject(Duel(Fuel("two")));
        Reject(Duel(new RuleDescriptor("Meteorites", ("Count", "0"))));
        foreach (var value in new[] { "NaN", "-1", "Infinity", "two" })
            Reject(Duel(new RuleDescriptor("Refueling", ("MaxDistance", value), ("Capacity", "1"), ("MaxAmount", "1"))));
    }

    [Fact]
    public void IndependentRuleChecksCompatibilityOnlyInItsServiceAndDefersInstallation()
    {
        var caller = Scope;
        int installed = 0;
        var a = Create();
        var b = Create(() =>
        {
            var owner = Scope;
            BattleRules.Register("Shield", p =>
            {
                Assert.Same(owner, Scope);
                if (p.FleetCount != 2 || !p.HasRule("FuelMovement"))
                    throw new ArgumentException("Expected a fuel duel.");
                var mode = p["Mode"];
                return () =>
                {
                    Assert.NotSame(owner, Scope);
                    Assert.Equal("light", mode);
                    installed++;
                };
            });
        });
        var one = a.Login("pilot", "pass");
        var two = b.Login("pilot", "pass");
        var v1 = a.UploadProgram(one, "python", "pass");
        var v2 = b.UploadProgram(two, "python", "pass");
        var shield = new RuleDescriptor("Shield", ("Mode", "light"));
        var custom = Duel(shield, Fuel("0"));
        Assert.Throws<ArgumentException>(() => a.SubmitApplication(one, v1.Id, custom));
        Assert.Throws<ArgumentException>(() => b.SubmitApplication(two, v2.Id, Duel(shield)));
        Assert.Same(caller, Scope);
        Assert.Empty(b.GetApplications(two));
        var request = b.SubmitApplication(two, v2.Id, custom);
        var prepared = b.PrepareConfiguration(Assert.Single(request.Configurations));
        Assert.Equal(custom, prepared.Configuration);
        Assert.Equal(0, installed);
        var games = new LocalGames();
        var game = Guid.NewGuid();
        games.Create(game, prepared.Configure);
        Assert.Equal(1, installed);
        games.Finish(game);
        Assert.Equal(ApplicationStatus.Active, a.SubmitApplication(one, v1.Id, Duel()).Status);
        Assert.Same(caller, Scope);
    }

    [Fact]
    public void NewVictoryConditionAffectsOnlyTheConfiguredGame()
    {
        var caller = Scope;
        var a = Create();
        var b = Create(() => BattleRules.Register("Victory.TimeLimit", p =>
        {
            var ticks = p.Integer("Ticks", 1);
            Func<object[], object> evaluate = _ =>
                Ioc.Resolve<long>("Battle.Time") >= ticks ? BattleOutcome.Draw : BattleOutcome.InProgress;
            return () => Ioc.Resolve<App.ICommand>("IoC.Register", "Battle.Evaluate", evaluate).Execute();
        }));
        var timed = new BattleConfiguration(2, [new("Victory.TimeLimit", ("Ticks", "2"))]);
        var one = a.Login("pilot", "pass");
        var two = b.Login("pilot", "pass");
        var v1 = a.UploadProgram(one, "python", "pass");
        var v2 = b.UploadProgram(two, "python", "pass");
        var standard = a.SubmitApplication(one, v1.Id, Duel());
        var special = b.SubmitApplication(two, v2.Id, timed);
        var games = new LocalGames();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        games.Create(first, a.PrepareConfiguration(Assert.Single(standard.Configurations)).Configure);
        games.Create(second, b.PrepareConfiguration(Assert.Single(special.Configurations)).Configure);
        Assert.Equal(BattleOutcome.InProgress, games.Advance(second).Outcome);
        Assert.Throws<ArgumentException>(() => a.SubmitApplication(one, v1.Id, timed));
        Assert.Same(caller, Scope);
        Assert.Equal(BattleOutcome.InProgress, games.Advance(first).Outcome);
        Assert.Equal(BattleOutcome.Draw, games.Advance(second).Outcome);
        Assert.Equal(BattleOutcome.InProgress, games.Advance(first).Outcome);
        games.Finish(first);
        Assert.Same(caller, Scope);
    }

    [Fact]
    public void BadRegistrationOrMissingInstallerRestoresCaller()
    {
        var caller = Scope;
        Assert.ThrowsAny<ArgumentException>(() => Create(() => BattleRules.Register(" ", _ => () => { })));
        Assert.ThrowsAny<ArgumentException>(() => Create(() => BattleRules.Register("Missing", null!)));
        var service = Create(() => BattleRules.Register("Missing", _ => null!));
        Assert.Throws<InvalidOperationException>(() => service.PrepareConfiguration(Duel(new RuleDescriptor("Missing"))));
        Assert.Same(caller, Scope);
    }

    [Fact]
    public void TwoRunningGamesKeepTheirRulesAndContinueAfterThePlayerStops()
    {
        var service = Create();
        var pilot = service.Login("pilot", "pass");
        var version = service.UploadProgram(pilot, "python", "pass");
        var request = service.SubmitApplication(pilot, version.Id, Duel(), Duel(Fuel("2"),
            new RuleDescriptor("ComputedVelocity"), new RuleDescriptor("Ammunition"),
            new RuleDescriptor("Refueling", ("MaxDistance", "2"), ("MaxAmount", "2"), ("Capacity", "6")),
            new RuleDescriptor("Meteorites", ("Count", "2"))));
        var games = new LocalGames();
        var id = Guid.NewGuid();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        Dictionary<string, object> Start(Guid game, int index)
        {
            var ship = new Dictionary<string, object>
            {
                ["Owner"] = pilot.PlayerId, ["Type"] = "Ship", ["Radius"] = .25, ["Position"] = new Vector(0, 0),
                ["Velocity"] = new Vector(1, 0), ["Speed"] = 1, ["Angle"] = new Angle(0, 8), ["Fuel"] = 5, ["Ammo"] = 1
            };
            var prepared = service.PrepareConfiguration(request.Configurations[index]);
            games.Create(game, () =>
            {
                Ioc.Resolve<App.ICommand>("IoC.Register", "Authorization.GetPermissions",
                    (object[] _) => new Dictionary<string, IEnumerable<string>> { ["*"] = ["*"] }).Execute();
                Ioc.Resolve<ICommand>("Game.Registry.Add", id, ship).Execute();
                prepared.Configure();
            });
            return ship;
        }
        var first = Start(a, 0);
        var second = Start(b, 1);
        var move = new LocalOrder(pilot.PlayerId, "Move", id);
        Assert.Equal(OrderStatus.Executed, Assert.Single(games.Advance(b, move).Orders).Status);
        Assert.Equal(3, second["Fuel"]);
        service.StopParticipation(pilot);
        Assert.Equal(ApplicationStatus.Withdrawn, service.GetApplication(pilot, request.Id).Status);
        Assert.Equal(new Vector(1, 0), games.Advance(a, move).Positions[id]);
        var tick = games.Advance(b, move);
        Assert.Equal(new Vector(2, 0), tick.Positions[id]);
        Assert.Equal(2, tick.Positions.Count);
        Assert.Equal(5, first["Fuel"]);
        Assert.Equal(1, second["Fuel"]);
        games.Finish(a);
        games.Finish(b);
    }
}
