using Moq;
using SpaceBattle.Lib;
using SpaceBattle.Lib.Command;
using SpaceBattle.Lib.Interfaces;

namespace SpaceBattle.Tests;

public class LocalBattleTests : ScopedTest
{
    private readonly LocalGames _games = new();
    private readonly Guid _a = Guid.NewGuid(), _b = Guid.NewGuid();
    private readonly Guid _pilot = Guid.NewGuid(), _target = Guid.NewGuid(), _third = Guid.NewGuid();

    private static void Register(string key, Func<object[], object> factory) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", key, factory).Execute();

    private void Create(Guid game, int targetY = 0, bool third = false, Action? configure = null,
        string[]? grants = null)
    {
        _games.Create(game, () =>
        {
            void Ship(Guid id, string owner, int x, int y)
            {
                var ship = new Dictionary<string, object> { ["Type"] = "Ship", ["Radius"] = .25,
                    ["Owner"] = owner, ["Position"] = new Vector(x, y), ["Velocity"] = new Vector(1, 0),
                    ["Angle"] = new Angle(6, 8), ["AngularVelocity"] = new Angle(2, 8) };
                Ioc.Resolve<ICommand>("Game.Registry.Add", id, ship).Execute();
            }
            Ship(_pilot, "A", 0, 0);
            Ship(_target, "B", 3, targetY);
            if (third) Ship(_third, "C", 10, 5);
            Register("Authorization.GetPermissions", args => new Dictionary<string, IEnumerable<string>>
            {
                [((string)args[0] switch { "A" => _pilot, "B" => _target, _ => _third }).ToString()] = grants ?? ["*"]
            });
            configure?.Invoke();
        });
    }

    private LocalOrder Order(string action, params object[] parameters) => new("A", action, _pilot, parameters);

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void TurnFireFlyAndResolveSweptContact(int y)
    {
        Create(_a, y);
        Create(_b);
        var first = _games.Advance(_a, Order("Rotate"), Order("Fire"));
        var shot = Assert.Single(first.Positions.Keys.Except([_pilot, _target]));
        Assert.Equal(new Vector(0, 0), first.Positions[shot]);
        Assert.Equal(new Vector(2, 0), _games.Advance(_a).Positions[shot]);
        var end = _games.Advance(_a);
        Assert.Equal(3, end.Number);
        if (y == 0)
        {
            Assert.Equal("A", end.Winner);
            Assert.Equal(_pilot, Assert.Single(end.Positions.Keys));
            Assert.Throws<KeyNotFoundException>(() => _games.Advance(_a));
        }
        else
        {
            Assert.Null(end.Winner);
            Assert.Contains(_target, end.Positions.Keys);
            Assert.Equal(new Vector(4, 0), end.Positions[shot]);
        }
        Assert.Equal(0, _games.State(_b).Number);
        Assert.Equal(2, _games.Advance(_b).Positions.Count);
    }

    [Fact]
    public void QueuedMoveDefersToSuccessfulOrdersAndStopCancelsReadyShell()
    {
        Create(_a);
        TickResult Tick(params LocalOrder[] orders) => _games.Advance(_a, orders);
        Assert.Equal(new Vector(0, 0), Tick(Order("Start", "Move"), Order("Start", "Move")).Positions[_pilot]);
        Assert.Equal(new Vector(1, 0), Tick(new LocalOrder("B", "Move", _pilot)).Positions[_pilot]);
        var two = Tick(Order("Move"), Order("Move"));
        Assert.Equal(new Vector(2, 0), two.Positions[_pilot]);
        Assert.Equal(new[] { OrderStatus.Executed, OrderStatus.Deferred }, two.Orders.Select(o => o.Status));
        var resumed = Tick();
        Assert.Equal(OrderStatus.Executed, Assert.Single(resumed.Orders).Status);
        Assert.Equal(new Vector(3, 0), resumed.Positions[_pilot]);
        Assert.Equal(new Vector(4, 0), Tick().Positions[_pilot]);
        Assert.Equal(new Vector(4, 0), Tick(Order("Stop", "Move")).Positions[_pilot]);
        Assert.Equal(new Vector(4, 0), Tick().Positions[_pilot]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompetingRepeatsUseOneSegmentAndDeferredStepGetsTheNextTurn(bool firstStepFails)
    {
        Create(_a, configure: () =>
        {
            Register("Battle.IsMovement", args => args[0] is "Move" or "Dash");
            Register("Commands.Dash", args => new Run(() =>
            {
                var ship = (IDictionary<string, object>)args[0];
                ship["Position"] = (Vector)ship["Position"] + new Vector(0, 2);
            }));
            if (firstStepFails)
            {
                Register("Commands.Move", _ => new Run(() => throw new IOException()));
                Register("ExceptionHandler", _ => new EmptyCommand());
            }
        });

        _games.Advance(_a, Order("Start", "Move"), Order("Start", "Dash"));
        Assert.Equal(firstStepFails ? new Vector(0, 2) : new Vector(1, 0), _games.Advance(_a).Positions[_pilot]);
        Assert.Equal(firstStepFails ? new Vector(0, 4) : new Vector(1, 2), _games.Advance(_a).Positions[_pilot]);
        if (!firstStepFails)
            Assert.Equal(new Vector(2, 2), _games.Advance(_a, Order("Stop", "Dash")).Positions[_pilot]);
    }

    [Fact]
    public void DeferralDoesNotReinsertAContinuationWithheldByTheReceiver()
    {
        Queue<ICommand>? queue = null;
        var sends = 0;
        Create(_a, configure: () =>
        {
            queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
            var receiver = new Mock<ICommandReceiver>();
            receiver.Setup(r => r.Receive(It.IsAny<ICommand>())).Callback<ICommand>(command =>
            {
                if (++sends != 3) queue.Enqueue(command);
            });
            Register("Game.Receiver", _ => receiver.Object);
            Register("Battle.IsMovement", args => args[0] is "Move" or "Dash");
            Register("Commands.Dash", args => Ioc.Resolve<ICommand>("Commands.Move", args));
        });

        _games.Advance(_a, Order("Start", "Move"), Order("Start", "Dash"));
        Assert.Equal(new Vector(1, 0), _games.Advance(_a).Positions[_pilot]);
        Assert.Single(queue!);
        Assert.Equal(new Vector(2, 0), _games.Advance(_a).Positions[_pilot]);
    }

    [Fact]
    public void LegacyGameQueueCanExecuteARepeatThatStopsItself()
    {
        object? scope = null;
        Queue<ICommand>? queue = null;
        var steps = 0;
        Create(_a, configure: () =>
        {
            scope = Ioc.Resolve<object>("IoC.Scope.Current");
            queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
            Register("Command.Time", _ => TimeSpan.FromSeconds(1));
            Register("Commands.SingleStep", args => new Run(() =>
            {
                steps++;
                Ioc.Resolve<ICommand>("Actions.Stop", args[0], "SingleStep").Execute();
            }));
        });
        _games.Execute(_a, "A", "Start", _pilot, "SingleStep");

        new Game(scope!).Execute();

        Assert.Equal(1, steps);
        Assert.Empty(queue!);
    }

    [Fact]
    public void StartForwardsParametersInOrderAndRejectsAnInvalidStepBeforeEnqueuing()
    {
        Queue<ICommand>? queue = null;
        Create(_a, configure: () =>
        {
            queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
            Register("Commands.Move", args =>
            {
                if (args is not [IDictionary<string, object> ship, int x, int y])
                    throw new ArgumentException("Expected two coordinates.");
                return new Run(() => ship["Position"] = (Vector)ship["Position"] + new Vector(x, y));
            });
        });

        Assert.Equal(new Vector(3, -2), _games.Advance(_a, Order("Move", 3, -2)).Positions[_pilot]);
        var rejected = _games.Advance(_a, Order("Start", "Move", 3));
        Assert.IsType<ArgumentException>(Assert.Single(rejected.Rejections));
        Assert.Empty(queue!);
        Assert.Empty(_games.Advance(_a, Order("Start", "Move", 3, -2)).Rejections);
        Assert.Equal(new Vector(6, -4), _games.Advance(_a).Positions[_pilot]);
    }

    [Fact]
    public void StartPermissionIsIndependentOfTheDirectOrderAndOfOtherRepeats()
    {
        Create(_a, grants: ["Start.Move", "Stop"]);
        Create(_b, grants: ["Move", "Start"]);
        var a = _games.Advance(_a, Order("Move"), Order("Start", "Move"), Order("Start", "Rotate"));
        var b = _games.Advance(_b, Order("Move"), Order("Start", "Move"));

        Assert.Equal([OrderStatus.Rejected, OrderStatus.Executed, OrderStatus.Rejected], a.Orders.Select(o => o.Status));
        Assert.Equal([OrderStatus.Executed, OrderStatus.Rejected], b.Orders.Select(o => o.Status));
        Assert.All(a.Rejections.Concat(b.Rejections), error => Assert.IsType<UnauthorizedAccessException>(error));
        Assert.Equal(new Vector(1, 0), _games.Advance(_a).Positions[_pilot]);
        Assert.Equal(new Vector(1, 0), _games.Advance(_b).Positions[_pilot]);
        Assert.Empty(_games.Advance(_a, Order("Stop", "Move")).Rejections);
    }

    [Fact]
    public void StartRejectsMissingEmptyAndNonStringActionNames()
    {
        Queue<ICommand>? queue = null;
        Create(_a, configure: () => queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue"));
        var result = _games.Advance(_a, Order("Start"), Order("Start", " "), Order("Start", 1));

        Assert.Equal(3, result.Rejections.Count);
        Assert.All(result.Rejections, error => Assert.IsType<ArgumentException>(error));
        Assert.Empty(queue!);
    }

    [Fact]
    public void FirstCommittedWinRejectsTheRemainingOrdersAndReadyQueue()
    {
        List<string> collected = [];
        Queue<ICommand>? queue = null;
        Create(_a, third: true, configure: () =>
        {
            queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
            Register("Commands.Collect", args => new Run(() =>
                collected.Add((string)((IDictionary<string, object>)args[0])["Owner"])));
            Register("Battle.Victory", _ => (Func<string?>)(() => collected.LastOrDefault()));
        });
        _games.Advance(_a, Order("Start", "Move"));

        var result = _games.Advance(_a, new LocalOrder("C", "Collect", _third), Order("Collect"));

        Assert.Equal(BattleStatus.Victory, result.Outcome.Status);
        Assert.Equal("C", result.Winner);
        Assert.Equal(["C"], collected);
        Assert.Equal([OrderStatus.Executed, OrderStatus.Rejected], result.Orders.Select(o => o.Status));
        Assert.Equal(new Vector(0, 0), result.Positions[_pilot]);
        Assert.Empty(queue!);
    }

    [Fact]
    public void LastOfThreeFleetsWinsAfterTheSecondElimination()
    {
        Create(_a, third: true, configure: () => Register("Commands.Eliminate", args =>
            Ioc.Resolve<ICommand>("Game.Registry.Delete", args[1])));
        var first = _games.Advance(_a, Order("Eliminate", _target));
        Assert.Equal(BattleStatus.InProgress, first.Outcome.Status);
        Assert.Null(first.Winner);
        Assert.Contains(_third, first.Positions.Keys);

        var final = _games.Advance(_a, Order("Eliminate", _third));
        Assert.Equal("A", final.Winner);
        Assert.Throws<KeyNotFoundException>(() => _games.Advance(_a));
    }

    [Fact]
    public void RemovingAllSurvivorsInOneCommittedReactionFinishesWithNoWinner()
    {
        Create(_a, configure: () => Register("Battle.Contacts", _ => new Run(() =>
        {
            Ioc.Resolve<ICommand>("Game.Registry.Delete", _pilot).Execute();
            Ioc.Resolve<ICommand>("Game.Registry.Delete", _target).Execute();
        })));
        Create(_b);

        var final = _games.Advance(_a);
        Assert.Equal(BattleStatus.Draw, final.Outcome.Status);
        Assert.Null(final.Winner);
        Assert.Empty(final.Positions);
        Assert.Throws<KeyNotFoundException>(() => _games.Advance(_a));
        Assert.Throws<KeyNotFoundException>(() => _games.Execute(_a, "A", "Move", _pilot));
        Assert.Equal(new Vector(1, 0), _games.Advance(_b, Order("Move")).Positions[_pilot]);
    }

    [Fact]
    public void ConfiguredFourFleetRosterUsesBasesAndReturnsTheWinningPlayer()
    {
        Guid[] bases = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        Create(_a, configure: () =>
        {
            Register("Battle.Survival.TargetType", _ => "Base");
            Register("Battle.Participants", _ => new Dictionary<string, string>
            {
                ["fleet-0"] = "A", ["fleet-1"] = "B", ["fleet-2"] = "C", ["fleet-3"] = "D"
            });
            for (var index = 0; index < bases.Length; index++)
            {
                Ioc.Resolve<ICommand>("Game.Registry.Add", bases[index],
                    new Dictionary<string, object> { ["Type"] = "Base", ["Fleet"] = $"fleet-{index}" }).Execute();
            }
            Register("Commands.Eliminate", args => Ioc.Resolve<ICommand>("Game.Registry.Delete", args[1]));
        });

        var first = _games.Advance(_a, Order("Eliminate", bases[0]), Order("Eliminate", bases[1]));
        Assert.Equal(BattleStatus.InProgress, first.Outcome.Status);
        var final = _games.Advance(_a, Order("Eliminate", bases[2]));
        Assert.Equal(BattleOutcome.Victory("D"), final.Outcome);
        Assert.Contains(_pilot, final.Positions.Keys);
    }

    [Fact]
    public void AGameCanInstallItsOwnOutcomeRuleAndFinishDuringAReadyAction()
    {
        var collected = false;
        Create(_a, configure: () =>
        {
            Register("Commands.Collect", _ => new Run(() => collected = true));
            Register("Battle.Outcome", _ => (Func<BattleOutcome>)(() =>
                collected ? BattleOutcome.Victory("A") : BattleOutcome.InProgress));
            Register("Battle.Contacts", _ => new Run(() => Assert.False(collected)));
        });
        Create(_b);
        Assert.Equal(BattleStatus.InProgress, _games.Advance(_a, Order("Start", "Collect")).Outcome.Status);

        Assert.Equal(BattleOutcome.Victory("A"), _games.Advance(_a).Outcome);
        Assert.Equal(BattleStatus.InProgress, _games.Advance(_b).Outcome.Status);
    }

    [Fact]
    public void ForeignFireAndFailedLaunchLeaveNoProjectileOrRepeat()
    {
        Queue<ICommand>? queue = null;
        var retained = new EmptyCommand();
        Create(_a, configure: () =>
        {
            queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
            var receiver = new Mock<ICommandReceiver>();
            receiver.Setup(r => r.Receive(It.IsAny<ICommand>())).Callback<ICommand>(cmd =>
            {
                queue.Enqueue(retained);
                queue.Enqueue(cmd);
                throw new IOException();
            });
            Register("Game.Receiver", _ => receiver.Object);
            Register("ExceptionHandler", _ => new EmptyCommand());
        });
        var result = _games.Advance(_a, new LocalOrder("B", "Fire", _pilot), Order("Fire"));
        Assert.Collection(result.Rejections, e => Assert.IsType<UnauthorizedAccessException>(e),
            e => Assert.IsType<IOException>(e));
        Assert.Same(retained, Assert.Single(queue!));
        Assert.Equal(2, result.Positions.Count);
        Assert.Null(result.Winner);
    }

    [Fact]
    public void PhaseFailurePreservesPublicationAndCallerAndStopsOnlyOneGame()
    {
        int contacts = 0;
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        Create(_a, configure: () => Register("Battle.Contacts", _ => new Run(() =>
        {
            if (++contacts == 2) throw new IOException();
        })));
        Create(_b);
        var published = _games.Advance(_a);
        Assert.Throws<IOException>(() => _games.Advance(_a, Order("Move")));
        Assert.Same(published, _games.State(_a));
        Assert.Equal(new Vector(0, 0), published.Positions[_pilot]);
        Assert.Throws<InvalidOperationException>(() => _games.Advance(_a));
        Assert.Throws<InvalidOperationException>(() => _games.Execute(_a, "A", "Move", _pilot));
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
        Assert.Equal(new Vector(1, 0), _games.Advance(_b, Order("Move")).Positions[_pilot]);
    }

    [Fact]
    public void IndependentRuleAndThreeFleetOrdersUseTheirOwnGame()
    {
        Create(_a, third: true);
        Create(_b, third: true, configure: () => Register("Commands.Move", args =>
            new Run(() => ((IDictionary<string, object>)args[0])["Position"] = new Vector(9, 9))));
        LocalOrder[] orders = [Order("Move"), new("B", "Move", _target), new("C", "Move", _third)];
        var b = _games.Advance(_b, orders);
        var a = _games.Advance(_a, orders);
        Assert.All(b.Positions.Values, v => Assert.Equal(new Vector(9, 9), v));
        Assert.Equal(new Vector(1, 0), a.Positions[_pilot]);
        Assert.Equal(new Vector(4, 0), a.Positions[_target]);
        Assert.Equal(new Vector(11, 5), a.Positions[_third]);
        Assert.Null(a.Winner);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void FullTurnUsesEightScheduledStepsAndStopsBeforeTheNinth(int direction)
    {
        IDictionary<string, object>? ship = null;
        Create(_a, configure: () =>
        {
            ship = Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", _pilot);
            ship["AngularVelocity"] = new Angle(direction, 8);
        });
        Create(_b);
        _games.Advance(_a, Order("Start", "Rotate"));
        for (var i = 1; i <= 8; i++)
        {
            _games.Advance(_a);
            Assert.Equal(new Angle(6 + direction * i, 8), ship!["Angle"]);
        }
        _games.Advance(_a, Order("Stop", "Rotate"));
        Assert.Equal(new Angle(6, 8), ship!["Angle"]);
        Assert.Equal(0, _games.State(_b).Number);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 2)]
    public void OnlySimultaneousShotsAreBothConsumed(bool together, int remaining)
    {
        Create(_a);
        _games.Advance(_a, together ? [Order("Rotate"), Order("Fire"), Order("Fire")] : [Order("Rotate"), Order("Fire")]);
        _games.Advance(_a, together ? [] : [Order("Fire")]);
        var end = _games.Advance(_a);
        Assert.Equal("A", end.Winner);
        Assert.Equal(remaining, end.Positions.Count);
        Assert.DoesNotContain(_target, end.Positions.Keys);
    }

    [Fact]
    public void RecursiveAdvanceCannotPublishAnExtraTick()
    {
        Create(_a, configure: () => Register("Commands.Nested", _ => new Run(() =>
            Assert.Throws<InvalidOperationException>(() => _games.Advance(_a)))));
        Assert.Equal(1, _games.Advance(_a, Order("Nested")).Number);
    }

    [Fact]
    public void FailedActiveStepIsHandledOnceAndCanBeRestarted()
    {
        int handled = 0;
        Queue<ICommand>? queue = null;
        Create(_a, configure: () =>
        {
            queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
            Register("Commands.Fail", _ => new Run(() => throw new IOException()));
            Register("ExceptionHandler", _ => new Run(() => handled++));
        });
        _games.Advance(_a, Order("Start", "Fail"));
        _games.Advance(_a);
        Assert.Empty(queue!);
        Assert.Equal(1, handled);
        _games.Advance(_a, Order("Start", "Fail"));
        Assert.Single(queue!);
    }

    [Fact]
    public void ComposedActionAndQueuedStepResolveTheSameShipOnlyInB()
    {
        Create(_a);
        Create(_b, configure: () =>
        {
            Register("Game.Action.Key", args => Equals(args[0], "Move") ? "Macro.Move" : $"Commands.{args[0]}");
            Register("Specs.Move", _ => new[] { "Commands.Mark", "Commands.Move" });
            Register("Commands.Mark", args => new Run(() =>
                ((IDictionary<string, object>)args[0])["Velocity"] = new Vector(1, -2)));
            Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", _pilot)["Position"] = new Vector(2, 3);
        });
        Assert.Equal(new Vector(3, 1), _games.Advance(_b, Order("Move")).Positions[_pilot]);
        _games.Advance(_b, Order("Start", "Move"));
        Assert.Equal(new Vector(4, -1), _games.Advance(_b).Positions[_pilot]);
        Assert.Equal(new Vector(1, 0), _games.Advance(_a, Order("Move")).Positions[_pilot]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnsupportedCapabilityIsRejectedBeforeEnqueue(bool wrongType)
    {
        Queue<ICommand>? queue = null;
        Create(_a, configure: () =>
        {
            queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
            var ship = Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", _pilot);
            ship.Remove("Type"); // An R1 object without a collision role.
            if (wrongType) ship["Velocity"] = "invalid";
            else ship.Remove("Velocity");
        });
        var result = _games.Advance(_a, Order("Start", "Move"));
        Assert.IsType<ArgumentException>(Assert.Single(result.Rejections));
        Assert.Empty(queue!);
        Assert.Equal(new Vector(0, 0), result.Positions[_pilot]);
    }

    [Fact]
    public void ContactRuleInOneGameCanConsumeBothShotsAndLeaveTheTargetAlive()
    {
        int hits = 0;
        Create(_a);
        Create(_b, configure: () => Register("Battle.Hit", _ => new Run(() =>
        {
            hits++;
            var registry = Ioc.Resolve<Dictionary<Guid, IDictionary<string, object>>>("Game.Registry");
            foreach (var id in registry.Where(p => Equals(p.Value["Type"], "Projectile")).Select(p => p.Key).ToArray())
                Ioc.Resolve<ICommand>("Game.Registry.Delete", id).Execute();
        })));
        foreach (var game in new[] { _a, _b })
        {
            _games.Advance(game, Order("Rotate"), Order("Fire"), Order("Fire"));
            _games.Advance(game);
        }
        var b = _games.Advance(_b);
        Assert.Equal(1, hits);
        Assert.Null(b.Winner);
        Assert.Equal(2, b.Positions.Count);
        Assert.Equal(2, _games.Advance(_b).Positions.Count);
        Assert.Equal("A", _games.Advance(_a).Winner);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CrossingTheSpawnPointCountsOnlyAfterTheProjectileExists(bool fireFirst)
    {
        Create(_a, configure: () =>
        {
            var target = Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", _target);
            target["Position"] = new Vector(-2, 0);
            target["Velocity"] = new Vector(4, 0);
        });
        var move = new LocalOrder("B", "Move", _target);
        var fire = Order("Fire");
        var result = _games.Advance(_a, fireFirst ? [fire, move] : [move, fire]);
        if (fireFirst)
            Assert.Equal(687_500, Assert.Single(result.Collisions!.Contacts).Time); // 1/2 + 1/2 × 3/8
        else
            Assert.Empty(result.Collisions!.Contacts);
        Assert.Equal(fireFirst ? "A" : null, result.Winner);
        Assert.Equal(!fireFirst, result.Positions.ContainsKey(_target));
    }

    [Fact]
    public void ItemsWithoutAPoseStayOutsideTheContactFrame()
    {
        var marker = Guid.NewGuid();
        Create(_a, configure: () => Register("Commands.MarkBattle", _ =>
            Ioc.Resolve<ICommand>("Game.Registry.Add", marker, new Dictionary<string, object>())));
        var result = _games.Advance(_a, Order("MarkBattle"), Order("Fire"));
        Assert.Empty(result.Rejections);
        Assert.Equal(3, result.Positions.Count);
        Assert.DoesNotContain(marker, result.Positions.Keys);
    }

    [Fact]
    public void StopBeforeThirdReadyMoveLeavesOtherFleetAndGameIndependent()
    {
        Create(_a);
        Create(_b);
        _games.Advance(_a, Order("Start", "Move"));
        Assert.Equal(new Vector(1, 0), _games.Advance(_a).Positions[_pilot]);
        _games.Advance(_b, Order("Rotate"));
        Assert.Equal(new Vector(2, 0), _games.Advance(_a).Positions[_pilot]);
        Assert.Equal(new Vector(2, 0), _games.Advance(_a, Order("Stop", "Move")).Positions[_pilot]);
        Assert.Equal(new Vector(2, 0), _games.Advance(_a).Positions[_pilot]);
        Assert.Equal(new Vector(0, 0), _games.State(_b).Positions[_pilot]);
    }

    private sealed class Run(Action action) : ICommand { public void Execute() => action(); }
}
