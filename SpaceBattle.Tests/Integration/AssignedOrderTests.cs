using SpaceBattle.Lib;

namespace SpaceBattle.Tests;

public sealed class AssignedOrderTests : ScopedTest
{
    private static object Scope => Ioc.Resolve<object>("IoC.Scope.Current");
    private static BattleConfiguration Duel => new(2, [new("Victory.LastFleet")]);

    private sealed class Identity : IPlayerIdentity
    {
        public string Register(string login, string password) => login;
        public string Verify(string login, string password) => login;
    }

    private static LocalParticipation Create(Action? configure = null) => new(() =>
    {
        Register("Participation.Identity", _ => new Identity());
        configure?.Invoke();
    });

    private static void Register(string key, Func<object[], object> factory) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", key, factory).Execute();

    private static BattleAssignment Assign(LocalParticipation service, BattleConfiguration rules,
        params PlayerContext[] players)
    {
        foreach (var player in players)
        {
            var program = service.UploadProgram(player, "python", "pass");
            service.SubmitApplication(player, program.Id, rules);
        }
        var proposal = Assert.IsType<MatchProposal>(service.Match());
        foreach (var player in players) service.ConfirmProposal(player, proposal.Id);
        return service.Assign(Guid.NewGuid(), proposal.Id, Guid.NewGuid());
    }

    [Fact]
    public void MemberCanOrderTheirShipAndOutsiderCannotAdvanceTheBattle()
    {
        var caller = Scope;
        var service = Create();
        var pilot = service.Login("pilot", "pass");
        var rival = service.Login("rival", "pass");
        var outsider = service.Login("outsider", "pass");
        var battle = Assign(service, Duel, pilot, rival);
        var ship = battle.Fleets[0].ShipId;
        var order = new PlayerOrder(pilot, "Move", ship);
        var before = service.Games.State(battle.GameId);
        Assert.Throws<UnauthorizedAccessException>(() =>
            service.Advance(battle.GameId, order, new PlayerOrder(outsider, "Move", ship)));
        Assert.Same(before, service.Games.State(battle.GameId));
        Assert.Same(caller, Scope);

        var tick = service.Advance(battle.GameId, order);
        Assert.Equal(OrderStatus.Executed, Assert.Single(tick.Orders).Status);
        Assert.Equal(pilot.PlayerId, tick.Orders[0].Participant);
        Assert.Equal(before.Positions[ship] + new Vector(1, 0), tick.Positions[ship]);
        Assert.Same(caller, Scope);
    }

    private static void Denied(LocalParticipation service, Guid gameId, params PlayerOrder[] orders)
    {
        var caller = Scope;
        var before = service.Games.State(gameId);
        Assert.Throws<UnauthorizedAccessException>(() => service.Advance(gameId, orders));
        Assert.Same(caller, Scope);
        Assert.Same(before, service.Games.State(gameId));
    }

    [Fact]
    public void SamePlayerIdFromAnotherServiceCannotCommandAnAssignedShip()
    {
        var service = Create();
        var pilot = service.Login("pilot", "pass");
        var rival = service.Login("rival", "pass");
        var foreign = Create().Login("pilot", "pass");
        Assert.Equal(pilot.PlayerId, foreign.PlayerId);
        var battle = Assign(service, Duel, pilot, rival);
        var ship = battle.Fleets[0].ShipId;
        Denied(service, battle.GameId, new PlayerOrder(foreign, "Move", ship));
        Denied(service, battle.GameId, new PlayerOrder(rival, "Move", ship));
        var again = service.Login("pilot", "pass");
        var result = service.Advance(battle.GameId, new PlayerOrder(again, "Move", ship),
            new PlayerOrder(rival, "Move", battle.Fleets[1].ShipId));
        Assert.Equal(new[] { "pilot", "rival" }, result.Orders.Select(o => o.Participant));
        Assert.All(result.Orders, o => Assert.Equal(OrderStatus.Executed, o.Status));
    }

    [Fact]
    public void ManualReplacementDoesNotInheritTheAssignmentEvenWithIdenticalFleets()
    {
        var caller = Scope;
        var service = Create();
        var pilot = service.Login("pilot", "pass");
        var battle = Assign(service, Duel, pilot, service.Login("rival", "pass"));
        var id = battle.GameId;
        var move = new PlayerOrder(pilot, "Move", battle.Fleets[0].ShipId);
        service.Games.Finish(id);
        Assert.Throws<KeyNotFoundException>(() => service.Advance(id, move));
        service.Games.Create(id, () => StartingFleets.Configure(battle));
        Denied(service, id, move);
        Denied(service, id);
        Assert.Same(caller, Scope);
    }

    // A custom setup supplies real game-local permission maps, keeping the standard Authorization.Check.
    private static void Configure(BattleAssignment battle, Dictionary<string, IEnumerable<string>> rights,
        string? grantee = null)
    {
        var roster = battle.Fleets.ToDictionary(f => f.FleetId, f => f.PlayerId);
        Register("Battle.Participants", _ => roster);
        Register("Authorization.GetPermissions", args =>
            (string)args[0] == (grantee ?? battle.Fleets[0].PlayerId) ? rights : new Dictionary<string, IEnumerable<string>>());
        for (var i = 0; i < battle.Fleets.Count; i++)
        {
            var fleet = battle.Fleets[i];
            void Add(Guid id, int y, int fuel) =>
                Ioc.Resolve<ICommand>("Game.Registry.Add", id, new Dictionary<string, object>
                {
                    ["Type"] = "Ship", ["Owner"] = fleet.PlayerId, ["Fleet"] = fleet.FleetId,
                    ["Position"] = new Vector(i * 8, y), ["Velocity"] = new Vector(1, 0),
                    ["Radius"] = .25, ["Fuel"] = fuel
                }).Execute();
            Add(fleet.ShipId, 0, 2);
            if (fleet.TankerId is Guid tanker) Add(tanker, 1, 4);
        }
    }

    [Fact]
    public void ObjectOwnershipAndWildcardDoNotMakeAnOutsiderAMember()
    {
        var probe = Guid.NewGuid();
        var service = Create(() => StartingFleets.Register(battle =>
        {
            Configure(battle, new() { ["*"] = ["*"] }, "outsider");
            Ioc.Resolve<ICommand>("Game.Registry.Add", probe, new Dictionary<string, object>
            {
                ["Type"] = "Probe", ["Owner"] = "outsider", ["Radius"] = .25,
                ["Position"] = new Vector(0, 4), ["Velocity"] = new Vector(1, 0)
            }).Execute();
        }));
        var outsider = service.Login("outsider", "pass");
        var id = Assign(service, Duel, service.Login("pilot", "pass"), service.Login("rival", "pass")).GameId;
        Denied(service, id, new PlayerOrder(outsider, "Move", probe));

        // The trusted host accepts the same object grant without requiring a player assignment.
        var tick = service.Games.Advance(id, new LocalOrder(outsider.PlayerId, "Move", probe));
        Assert.Equal(new Vector(1, 4), tick.Positions[probe]);
    }

    [Fact]
    public void SameShipAddressUsesIndependentGrantsAndVictoryRulesAfterLeavingMatchmaking()
    {
        var caller = Scope;
        var service = Create(() =>
        {
            BattleRules.Register("Victory.FirstStart", _ => () =>
                Register("Battle.Evaluate", args => BattleOutcome.Victory(((BattleChange)args[0]).Participant!)));
            StartingFleets.Register(battle =>
            {
                if (battle.Configuration.Rules.Any(r => r.Name == "Victory.FirstStart"))
                    Configure(battle, new() { [battle.Fleets[0].ShipId.ToString()] = ["Start.Move"] });
                else
                    StartingFleets.Configure(battle);
            });
        });
        var pilot = service.Login("pilot", "pass");
        var a = Assign(service, Duel, pilot, service.Login("rival", "pass"));
        var b = Assign(service, new(2, [new("Victory.FirstStart")]), pilot, service.Login("other", "pass"));
        var ship = a.Fleets[0].ShipId;
        Assert.Equal(ship, b.Fleets[0].ShipId);
        service.StopParticipation(pilot);
        var move = new PlayerOrder(pilot, "Move", ship);
        var first = service.Advance(a.GameId, move);
        Assert.Equal(new Vector(1, 0), first.Positions[ship]);
        Denied(service, b.GameId, move);
        Assert.Equal(new Vector(0, 0), service.Games.State(b.GameId).Positions[ship]);
        var victory = service.Advance(b.GameId, new PlayerOrder(pilot, "Start", ship, "Move"));
        Assert.Equal(pilot.PlayerId, victory.Winner);
        Assert.Throws<KeyNotFoundException>(() => service.Advance(b.GameId));
        Assert.Same(first, service.Games.State(a.GameId));
        Assert.Equal(new Vector(2, 0), service.Advance(a.GameId, move).Positions[ship]);
        Assert.Same(caller, Scope);
    }

    [Fact]
    public void WildcardCannotOverrideOwnerAndMoveDoesNotGrantStart()
    {
        var rights = new Dictionary<string, IEnumerable<string>> { ["*"] = ["*"] };
        var service = Create(() => StartingFleets.Register(a => Configure(a, rights)));
        var pilot = service.Login("pilot", "pass");
        var battle = Assign(service, Duel, pilot, service.Login("rival", "pass"));
        var ship = battle.Fleets[0].ShipId;
        Denied(service, battle.GameId, new PlayerOrder(pilot, "Move", battle.Fleets[1].ShipId));
        rights.Clear();
        rights[ship.ToString()] = ["Move"];
        var move = new PlayerOrder(pilot, "Move", ship);
        Denied(service, battle.GameId, move, new PlayerOrder(pilot, "Start", ship, "Move"));
        Assert.Equal(new Vector(0, 0), service.Advance(battle.GameId).Positions[ship]);
        Assert.Equal(new Vector(1, 0), service.Advance(battle.GameId, move).Positions[ship]);
    }

    [Fact]
    public void RefusalPreservesBothTheDeferredOrderAndTheQueuedRepeat()
    {
        var service = new LocalParticipation();
        service.Register("pilot", "pass");
        service.Register("rival", "pass");
        var pilot = service.Login("pilot", "pass");
        var rival = service.Login("rival", "pass");
        var battle = Assign(service, Duel, pilot, rival);
        var id = battle.GameId;
        var ship = battle.Fleets[0].ShipId;
        var other = battle.Fleets[1].ShipId;
        var move = new PlayerOrder(pilot, "Move", ship);
        var first = service.Advance(id, move, move, new PlayerOrder(rival, "Start", other, "Move"));
        Assert.Equal(OrderStatus.Deferred, first.Orders[1].Status);
        Denied(service, id, new PlayerOrder(rival, "Stop", other, "Move"), new PlayerOrder(rival, "Move", ship));
        var second = service.Advance(id);
        Assert.Equal(2, second.Number);
        Assert.Equal(OrderStatus.Executed, Assert.Single(second.Orders).Status);
        Assert.Equal(new Vector(2, 0), second.Positions[ship]);
        Assert.Equal(new Vector(7, 0), second.Positions[other]);
        var stopped = service.Advance(id, new PlayerOrder(rival, "Stop", other, "Move"));
        Assert.Equal(second.Positions[other], stopped.Positions[other]);
    }

    private static BattleConfiguration WithFuel => new(2, [
        new("Victory.LastFleet"), new("Refueling", ("Capacity", "4"), ("MaxDistance", "1"), ("MaxAmount", "2"))
    ]);

    [Fact]
    public void RecipientNeedsPermissionBeforeEitherFormOfTransferCanStart()
    {
        var rights = new Dictionary<string, IEnumerable<string>>();
        IDictionary<string, object> source = null!, target = null!;
        var service = Create(() => StartingFleets.Register(a =>
        {
            Configure(a, rights);
            var fleet = a.Fleets[0];
            source = Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", fleet.TankerId!.Value);
            target = Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", fleet.ShipId);
        }));
        var pilot = service.Login("pilot", "pass");
        var battle = Assign(service, WithFuel, pilot, service.Login("rival", "pass"));
        var id = battle.GameId;
        var tanker = battle.Fleets[0].TankerId!.Value;
        var ship = battle.Fleets[0].ShipId;
        rights[tanker.ToString()] = ["Refuel", "Start.Refuel"];
        var single = new PlayerOrder(pilot, "Refuel", tanker, ship, 1);
        var repeat = new PlayerOrder(pilot, "Start", tanker, "Refuel", ship, 1);
        Denied(service, id, single);
        Denied(service, id, repeat);
        Assert.False(source.ContainsKey("repeatableRefuel"));
        rights[ship.ToString()] = ["ReceiveFuel"];
        service.Advance(id);
        Assert.Equal(4, source["Fuel"]);
        Assert.Equal(2, target["Fuel"]);
        Assert.Empty(service.Advance(id, single, repeat).Rejections);
        Assert.Equal(3, source["Fuel"]);
        Assert.Equal(3, target["Fuel"]);
        service.Advance(id);
        Assert.Equal(2, source["Fuel"]);
        Assert.Equal(4, target["Fuel"]);
    }

    [Fact]
    public void InvalidTransferArgumentsStayWithTheCommandFactory()
    {
        var service = Create();
        var pilot = service.Login("pilot", "pass");
        var battle = Assign(service, WithFuel, pilot, service.Login("rival", "pass"));
        var tanker = battle.Fleets[0].TankerId!.Value;
        var tick = service.Advance(battle.GameId,
            new PlayerOrder(pilot, "Refuel", tanker),
            new PlayerOrder(pilot, "Refuel", tanker, "invalid", 1),
            new PlayerOrder(pilot, "Start", tanker, "Refuel"),
            new PlayerOrder(pilot, "Start", tanker, "Refuel", "invalid", 1),
            new PlayerOrder(pilot, "Start", tanker, "Move", 1, 2),
            new PlayerOrder(pilot, "Move", tanker));
        Assert.All(tick.Orders.Take(4), o => Assert.IsType<ArgumentException>(o.Error));
        Assert.Equal(OrderStatus.Executed, tick.Orders.Last().Status);
    }
}
