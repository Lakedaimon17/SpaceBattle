using SpaceBattle.Lib;
using SpaceBattle.Lib.Command;
using SpaceBattle.Lib.Interfaces;

namespace SpaceBattle.Tests;

public class BattleAcceptanceTests : ScopedTest
{
    private readonly LocalGames _games = new();
    private readonly Guid _game = Guid.NewGuid(), _a = Guid.NewGuid(), _b = Guid.NewGuid();

    private static void Register(string key, Func<object[], object> factory) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", key, factory).Execute();

    private static void Add(Guid id, string owner, int x, int vx, string type = "Ship")
    {
        Ioc.Resolve<ICommand>("Game.Registry.Add", id, new Dictionary<string, object>
        {
            ["Id"] = id, ["Owner"] = owner, ["Type"] = type, ["Radius"] = .25,
            ["Position"] = new Vector(x, 0), ["Velocity"] = new Vector(vx, 0),
            ["Angle"] = new Angle(0, 8), ["AngularVelocity"] = new Angle(1, 8)
        }).Execute();
    }

    private void Create(Action? configure = null)
    {
        _games.Create(_game, () =>
        {
            Add(_a, "A", -1, 1);
            Add(_b, "B", 1, -1);
            Register("Authorization.GetPermissions", _ => new Dictionary<string, IEnumerable<string>> { ["*"] = ["*"] });
            configure?.Invoke();
        });
    }

    private LocalOrder Order(string action, params object[] parameters) => new("A", action, _a, parameters);
    private sealed class Run(Action action) : ICommand { public void Execute() => action(); }
    private sealed class Receiver(Action<ICommand> receive) : ICommandReceiver { public void Receive(ICommand command) => receive(command); }

    [Fact]
    public void InvalidInitialStatePreventsPublicationAndFreesTheId()
    {
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        Assert.Throws<InvalidCastException>(() => Create(() =>
            Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", _a)["Position"] = "invalid"));
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
        Assert.Throws<KeyNotFoundException>(() => _games.State(_game));
        Create();
        _games.Execute(_game, "A", "Move", _a);
        Assert.Equal(new Vector(-1, 0), _games.State(_game).Positions[_a]);
    }

    [Theory]
    [InlineData("Macro.Move")]
    [InlineData("Macro.Rotate")]
    public void CyclicSpecFailsBeforeGameBecomesActive(string next)
    {
        Assert.Throws<InvalidOperationException>(() => Create(() =>
        {
            Register("Specs.Move", _ => new[] { next });
            Register("Specs.Rotate", _ => new[] { "Macro.Move" });
        }));
        Create();
        Assert.Equal(1, _games.Advance(_game).Number);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DictionaryOrdersShareTheStepAndCancellation(bool parameters)
    {
        object? scope = null;
        var order = new Dictionary<string, object> { ["Action"] = "Move" };
        Create(() =>
        {
            scope = Ioc.Resolve<object>("IoC.Scope.Current");
            order["Object"] = Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", _a);
            if (parameters) order["Parameters"] = new object[] { 4 };
            Register("Commands.Move", args =>
            {
                Assert.Same(order["Object"], args[0]);
                Assert.Equal(parameters ? 2 : 1, args.Length);
                if (parameters) Assert.Equal(4, args[1]);
                return new Run(() => ((IDictionary<string, object>)args[0])["Position"] = new Vector(2, 0));
            });
        });
        using var entered = GameScopes.Enter(scope!);
        Ioc.Resolve<ICommand>("Actions.Start", order).Execute();
        Assert.Equal(new Vector(2, 0), _games.Advance(_game).Positions[_a]);
        Ioc.Resolve<ICommand>("Actions.Stop", order).Execute();
        _games.Advance(_game);
        Assert.Empty(Ioc.Resolve<Queue<ICommand>>("Game.Queue"));
    }

    [Fact]
    public void EarlierHitWinsAndSkipsLaterReturnHit()
    {
        Create(() =>
        {
            var fast = Guid.NewGuid();
            var slow = Guid.NewGuid();

            Add(slow, "B", 1, -3, "Projectile");
            Add(fast, "A", -1, 4, "Projectile");
            foreach (var id in new[] { fast, slow })
                Ioc.Resolve<ICommand>("Actions.Start",
                    Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", id), "Move").Execute();
        });
        var result = _games.Advance(_game);
        Assert.Equal(BattleOutcome.Victory("A"), result.Outcome);
    }

    [Fact]
    public void ForeignObjectIsDeniedEvenWithPermissionGrant()
    {
        Create();
        var result = _games.Advance(_game, new LocalOrder("A", "Move", _b));
        Assert.Equal(OrderStatus.Rejected, result.Orders.Single().Status);
    }

    [Fact]
    public void ANewFleetDoesNotAddItselfToTheAgreedRoster()
    {
        var c = Guid.NewGuid();
        Create(() =>
        {
            Register("Commands.Spawn", _ => new Run(() => Add(c, "C", 10, 0)));
            Register("Commands.Eliminate", _ => Ioc.Resolve<ICommand>("Game.Registry.Delete", _b));
        });
        _games.Advance(_game, Order("Spawn"));
        var result = _games.Advance(_game, Order("Eliminate"));
        Assert.Equal(BattleOutcome.Victory("A"), result.Outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFailedRepeatDoesNotReserveMovementForTheTick(bool enqueueBeforeFailure)
    {
        int sends = 0;
        Queue<ICommand> queue = null!;
        IDictionary<string, object> ship = null!;
        Create(() =>
        {
            queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
            ship = Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", _a);
            Register("Game.Receiver", _ => new Receiver(command =>
            {
                if (++sends == 3)
                {
                    if (enqueueBeforeFailure) queue.Enqueue(command);
                    throw new IOException("Unable to publish continuation.");
                }
                queue.Enqueue(command);
            }));
            Register("ExceptionHandler", args => new Run(() => Assert.IsType<IOException>(args[0])));
            Register("Battle.IsMovement", args => (string)args[0] is "Move" or "Up");
            Register("Commands.Up", args => new Run(() =>
            {
                var item = (IDictionary<string, object>)args[0];
                item["Position"] = (Vector)item["Position"] + new Vector(0, 2);
            }));
        });
        _games.Advance(_game, Order("Start", "Move"), Order("Start", "Up"));
        var result = _games.Advance(_game);
        Assert.Equal(new Vector(-1, 2), result.Positions[_a]);
        Assert.False(ship.ContainsKey("repeatableMove"));
        Assert.Same(ship["repeatableUp"], Assert.Single(queue));
        Assert.Equal(new Vector(-1, 4), _games.Advance(_game).Positions[_a]);
    }

    [Fact]
    public void ADeferredOrderGetsTerminalRejectionWhenBattleFinishesInSameTick()
    {
        var won = false;
        Create(() =>
        {
            Register("Commands.Collect", _ => new Run(() => won = true));
            Register("Battle.Outcome", _ => (Func<BattleOutcome>)(() => won ? BattleOutcome.Victory("A") : BattleOutcome.InProgress));
        });
        var result = _games.Advance(_game, Order("Move"), Order("Move"), Order("Collect"));
        Assert.Equal(new[] { OrderStatus.Executed, OrderStatus.Rejected, OrderStatus.Executed }, result.Orders.Select(o => o.Status));
        Assert.IsType<InvalidOperationException>(Assert.Single(result.Rejections));
        Assert.Throws<KeyNotFoundException>(() => _games.Advance(_game));
    }

    [Fact]
    public void ReentrantExecuteDoesNotBypassTheOneSegmentGate()
    {
        Create(() => Register("Commands.Nested", _ => new Run(() =>
            Assert.Throws<InvalidOperationException>(() => _games.Execute(_game, "A", "Move", _a)))));
        var result = _games.Advance(_game, Order("Move"), Order("Nested"));
        Assert.Equal(new Vector(0, 0), result.Positions[_a]);
    }

    [Fact]
    public void RuntimeFailureReadingInitialStateStopsTheBattle()
    {
        IDictionary<string, object> ship = null!;
        Create(() => { ship = Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", _a); });
        ship["Position"] = "invalid";
        Assert.Throws<InvalidCastException>(() => _games.Advance(_game));
        ship["Position"] = new Vector(-1, 0);
        Assert.Throws<InvalidOperationException>(() => _games.Advance(_game));
    }

    [Fact]
    public void FirstWinningHitSkipsTheNextReactionInBaseProfile()
    {
        int hits = 0;
        Create(() =>
        {
            foreach (var x in new[] { -1, 0 })
            {
                var shot = Guid.NewGuid();
                Add(shot, "A", x, 3, "Projectile");
                Ioc.Resolve<ICommand>("Actions.Start",
                    Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", shot), "Move").Execute();
            }
            Register("Battle.Hit", _ => new Run(() => hits++));
            Register("Battle.Outcome", _ => (Func<BattleOutcome>)(() => hits switch
            {
                0 => BattleOutcome.InProgress,
                1 => BattleOutcome.Victory("A"),
                _ => BattleOutcome.Victory("B")
            }));
        });
        var result = _games.Advance(_game);
        Assert.Equal(BattleOutcome.Victory("A"), result.Outcome);
    }

    [Fact]
    public void AReactionCannotChangeTheAlreadyRecordedEndOfATrajectory()
    {
        int hits = 0;
        var other = Guid.NewGuid();
        Create(() =>
        {
            Add(other, "B", 3, 0);
            // The first hit at 1/4 moves the second target before its recorded hit at 1/2.
            foreach (var (x, speed) in new[] { (0, 2), (2, 1) })
            {
                var shot = Guid.NewGuid();
                Add(shot, "A", x, speed, "Projectile");
                Ioc.Resolve<ICommand>("Actions.Start",
                    Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", shot), "Move").Execute();
            }
            Register("Battle.Hit", args => new Run(() =>
            {
                hits++;
                Ioc.Resolve<ICommand>("Game.Registry.Delete", args[0]).Execute();
                Ioc.Resolve<ICommand>("Game.Registry.Delete", args[1]).Execute();
                if (hits == 1)
                {
                    Assert.Equal(_b, args[1]);
                    Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", other)["Position"] = new Vector(30, 0);
                }
                else Assert.Equal(other, args[1]);
            }));
        });
        _games.Advance(_game);
        Assert.Equal(2, hits);
    }

    [Fact]
    public void FiringUsesPositionAndCourseWithoutOtherShipCapabilities()
    {
        Create(() =>
        {
            var ship = Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", _a);
            ship.Remove("Velocity");
            ship.Remove("AngularVelocity");
        });
        var result = _games.Advance(_game, Order("Fire"));
        Assert.Equal(OrderStatus.Executed, result.Orders.Single().Status);
        Assert.Equal(3, result.Positions.Count);
        Assert.Equal(BattleOutcome.Victory("A"), _games.Advance(_game).Outcome);
    }

    [Fact]
    public void FourOwnersUseOnlyTheirOwnIdsAndTheRemainingFleetWins()
    {
        var third = Guid.NewGuid();
        var fourth = Guid.NewGuid();
        Create(() =>
        {
            Add(third, "C", 10, 2);
            Add(fourth, "D", 20, -2);
            Register("Commands.Retire", args => Ioc.Resolve<ICommand>("Game.Registry.Delete",
                ((IDictionary<string, object>)args[0])["Id"]));
        });
        var moved = _games.Advance(_game, Order("Move"), new("B", "Move", _b),
            new("C", "Move", third), new("D", "Move", fourth));
        Assert.All(moved.Orders, outcome => Assert.Equal(OrderStatus.Executed, outcome.Status));
        Assert.Equal(new Vector(0, 0), moved.Positions[_a]);
        Assert.Equal(new Vector(0, 0), moved.Positions[_b]);
        Assert.Equal(new Vector(12, 0), moved.Positions[third]);
        Assert.Equal(new Vector(18, 0), moved.Positions[fourth]);
        Assert.False(_games.Advance(_game, Order("Retire"), new("B", "Retire", _b)).Outcome.IsFinished);
        Assert.Equal("D", _games.Advance(_game, new LocalOrder("C", "Retire", third)).Winner);
    }

    [Fact]
    public void ExplicitRosterIsCopiedAndCannotChangeTheWinnerAfterSetup()
    {
        var players = new Dictionary<string, string> { ["A"] = "pilot", ["B"] = "opponent" };
        Create(() => Register("Battle.Participants", _ => players));
        players.Clear();
        _games.Advance(_game, Order("Fire"));
        Assert.Equal(BattleOutcome.Victory("pilot"), _games.Advance(_game).Outcome);
    }

    [Fact]
    public void DeferredMovementRechecksRightsBeforeExecuting()
    {
        IDictionary<string, object> ship = null!;
        Create(() => ship = Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", _a));
        var first = _games.Advance(_game, Order("Move"), Order("Move"));
        Assert.Equal(OrderStatus.Deferred, first.Orders[1].Status);
        ship["Owner"] = "B";
        var next = _games.Advance(_game);
        Assert.IsType<UnauthorizedAccessException>(Assert.Single(next.Rejections));
        Assert.Equal(first.Positions[_a], next.Positions[_a]);
    }

    [Fact]
    public void CustomRuleSeesOnlyCommittedOrdersAndStopsAtFirstSuccess()
    {
        var other = Guid.NewGuid();
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        var changes = new List<BattleChange>();
        Create();
        _games.Create(other, () =>
        {
            Add(_a, "A", -1, 1);
            Add(_b, "B", 1, -1);
            Register("Authorization.GetPermissions", _ => new Dictionary<string, IEnumerable<string>> { ["*"] = ["*"] });
            Register("Commands.Collect", args => new Run(() =>
                ((IDictionary<string, object>)args[0])["Collected"] = 1));
            Register("Battle.Evaluate", args =>
            {
                var change = Assert.IsType<BattleChange>(Assert.Single(args));
                changes.Add(change);
                var ship = Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", change.ObjectId!.Value);
                Assert.Equal(1, ship["Collected"]);
                return BattleOutcome.Victory(change.Participant!);
            });
        });
        var orders = new[] { new LocalOrder("B", "Collect", _a), Order("Collect"), new LocalOrder("B", "Collect", _b) };
        Assert.Equal(BattleStatus.InProgress, _games.Advance(_game, orders).Outcome.Status);
        var end = _games.Advance(other, orders);
        Assert.Equal(new BattleChange(BattleChangeKind.Order, _a, "Collect", "A"), Assert.Single(changes));
        Assert.Equal(BattleOutcome.Victory("A"), end.Outcome);
        Assert.Equal([OrderStatus.Rejected, OrderStatus.Executed, OrderStatus.Rejected], end.Orders.Select(o => o.Status));
        Assert.Equal(new Vector(0, 0), _games.Advance(_game, Order("Move")).Positions[_a]);
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
    }

    [Fact]
    public void OutcomeReceivesCommittedFlightAndHitInOrder()
    {
        var changes = new List<BattleChange>();
        Create(() => Register("Battle.Evaluate", args =>
        {
            changes.Add((BattleChange)args[0]);
            return Ioc.Resolve<Func<BattleOutcome>>("Battle.Outcome")();
        }));
        var fired = _games.Advance(_game, Order("Fire"));
        var shot = Assert.Single(fired.Positions.Keys.Except([_a, _b]));
        changes.Clear();
        Assert.Equal("A", _games.Advance(_game).Winner);
        Assert.Equal([new BattleChange(BattleChangeKind.Ready, shot, "Move"),
            new BattleChange(BattleChangeKind.Hit, shot, "Hit", OtherId: _b)], changes);
    }

    [Fact]
    public void AcyclicNestedSpecBuildsTheSameTargetForTheWholeStep()
    {
        Create(() =>
        {
            Register("Specs.Move", _ => new[] { "Macro.Rotate", "Commands.Move" });
            Register("Specs.Rotate", _ => new[] { "Commands.Rotate" });
            Register("Game.Action.Key", _ => "Macro.Move");
        });
        Assert.Equal(new Vector(0, 0), _games.Advance(_game, Order("Move")).Positions[_a]);
    }
}
