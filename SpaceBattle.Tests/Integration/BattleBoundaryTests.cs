using SpaceBattle.Lib;
using SpaceBattle.Lib.Command;

namespace SpaceBattle.Tests;

public sealed class BattleBoundaryTests : ScopedTest
{
    private readonly LocalGames _games = new();
    private readonly Guid _game = Guid.NewGuid(), _a = Guid.NewGuid(), _b = Guid.NewGuid();

    private sealed class Run(Action action) : ICommand
    {
        public void Execute() => action();
    }

    private static void Register(string key, Func<object[], object> factory) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", key, factory).Execute();

    private static IDictionary<string, object> Add(Guid id, string player, int x, string type = "Ship")
    {
        var item = new Dictionary<string, object>
        {
            ["Type"] = type, ["Owner"] = player, ["Position"] = new Vector(x, 0), ["Velocity"] = new Vector(1, 0),
            ["Angle"] = new Angle(0, 8), ["AngularVelocity"] = new Angle(2, 8), ["Radius"] = .25
        };
        Ioc.Resolve<ICommand>("Game.Registry.Add", id, item).Execute();
        return item;
    }

    private void Create(Action<IDictionary<string, object>, IDictionary<string, object>> configure,
        LocalGames? catalog = null)
    {
        (catalog ?? _games).Create(_game, () =>
        {
            Register("Authorization.GetPermissions", _ => new Dictionary<string, IEnumerable<string>> { ["*"] = ["*"] });
            configure(Add(_a, "A", 0), Add(_b, "B", 2));
        });
    }

    private LocalOrder Order(string action, params object[] args) => new("A", action, _a, args);
    private TickResult Tick(params LocalOrder[] orders) => _games.Advance(_game, orders);

    [Fact]
    public void InferredRosterMapsFleetToItsOwner()
    {
        Create((a, b) =>
        {
            a["Fleet"] = "red";
            b["Fleet"] = "blue";
            Add(Guid.NewGuid(), "A", -1)["Fleet"] = "red";
        });
        Tick(Order("Fire"));
        Assert.Equal("A", Tick().Winner);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AmbiguousFleetRequiresExplicitRoster(bool missing)
    {
        void Configure(IDictionary<string, object> a, IDictionary<string, object> b)
        {
            a["Fleet"] = b["Fleet"] = "red";
            if (missing) a.Remove("Owner");
        }
        Assert.Throws<InvalidOperationException>(() => Create(Configure));
        Assert.Throws<KeyNotFoundException>(() => _games.State(_game));
        Create((a, b) =>
        {
            Configure(a, b);
            Register("Battle.Participants", _ => new Dictionary<string, string> { ["red"] = "A", ["blue"] = "B" });
        });
        Assert.Equal("A", Tick().Winner);
    }

    [Fact]
    public void CancelledShellCannotWinAndRestartRunsOnlyNextTick()
    {
        Create((_, _) => Register("Battle.Evaluate", args =>
            ((BattleChange)args[0]).Kind == BattleChangeKind.Ready ? BattleOutcome.Victory("A") : BattleOutcome.InProgress));
        Tick(Order("Start", "Move"));
        var stopped = Tick(Order("Stop", "Move"), Order("Start", "Move"));
        Assert.Equal(new Vector(0, 0), stopped.Positions[_a]);
        Assert.False(stopped.Outcome.IsFinished);
        var moved = Tick();
        Assert.Equal("A", moved.Winner);
        Assert.Equal(new Vector(1, 0), moved.Positions[_a]);
    }

    [Fact]
    public void RemovedRepeatTargetKeepsItsOriginalAddress()
    {
        BattleChange? ready = null;
        Create((_, _) =>
        {
            Register("Commands.Retire", _ => Ioc.Resolve<ICommand>("Game.Registry.Delete", _a));
            Register("Battle.Evaluate", args =>
            {
                var change = (BattleChange)args[0];
                if (change.Kind == BattleChangeKind.Ready) ready = change;
                return BattleOutcome.InProgress;
            });
        });
        Tick(Order("Start", "Retire"));
        Assert.DoesNotContain(_a, Tick().Positions.Keys);
        Assert.Equal(new BattleChange(BattleChangeKind.Ready, _a, "Retire"), ready);
    }

    [Theory]
    [InlineData("Angle")]
    [InlineData("Position")]
    [InlineData("Owner")]
    public void InvalidFireRejectedBeforeLaunchWithoutStoppingBattle(string missing)
    {
        Queue<ICommand> queue = null!;
        Create((a, _) =>
        {
            a["Fleet"] = "red";
            a.Remove(missing);
            Register("Battle.Participants", _ => new Dictionary<string, string> { ["red"] = "A", ["B"] = "B" });
            queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
        });
        var result = Tick(Order("Start", "Fire"), Order("Fire"));
        Assert.All(result.Orders, o => Assert.Equal(OrderStatus.Rejected, o.Status));
        Assert.Empty(queue);
        Assert.Equal(2, Tick().Number);
    }

    [Fact]
    public void ScheduledFireReadsTheCourseAtExecution()
    {
        Create((_, _) => { });
        Tick(Order("Start", "Fire"));
        var launch = Tick(Order("Rotate"));
        var shot = Assert.Single(launch.Positions.Keys.Except([_a, _b]));
        Assert.Equal(new Vector(0, 2), Tick(Order("Stop", "Fire")).Positions[shot]);
    }

    [Fact]
    public void NestedCatalogDoesNotInheritPrivateCommandsAndRestoresCaller()
    {
        LocalGames inner = null!;
        Create((_, _) =>
        {
            Register("Commands.Private", _ => new Run(() => { }));
            var caller = Ioc.Resolve<object>("IoC.Scope.Current");
            inner = new LocalGames();
            Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
        });
        Create((_, _) => { }, inner);
        Assert.Equal(OrderStatus.Executed, Tick(Order("Private")).Orders.Single().Status);
        Assert.Equal(OrderStatus.Rejected, inner.Advance(_game, Order("Private")).Orders.Single().Status);
        Assert.Equal(new Vector(1, 0), inner.Advance(_game, Order("Move")).Positions[_a]);
        Assert.Equal(new Vector(0, 0), _games.State(_game).Positions[_a]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OldContactCannotHitReusedId(bool replaceShot)
    {
        var other = Guid.NewGuid();
        var later = Guid.NewGuid();
        var replacement = replaceShot ? later : other;
        int hits = 0;
        Create((_, _) =>
        {
            Add(other, "B", 5);
            void Launch(Guid id, int x)
            {
                var shot = Add(id, "A", x, "Projectile");
                shot["Velocity"] = new Vector(2, 0);
                Ioc.Resolve<ICommand>("Actions.Start", shot, "Move").Execute();
            }
            Launch(Guid.NewGuid(), 1);
            Launch(later, 3);
            Register("Battle.Hit", args => new Run(() =>
            {
                new DestroyObjectsCommand((Guid)args[0], (Guid)args[1]).Execute();
                if (++hits == 1)
                {
                    Ioc.Resolve<ICommand>("Game.Registry.Delete", replacement).Execute();
                    Add(replacement, "B", 100);
                }
            }));
        });
        var result = Tick();
        Assert.Equal(new[] { 250_000, 750_000 }, result.Collisions!.Contacts.Select(c => c.Time));
        Assert.Equal(1, hits);
        Assert.Equal(new Vector(100, 0), result.Positions[replacement]);
        Assert.False(result.Outcome.IsFinished);
    }

    [Fact]
    public void UnhandledDirectFailureStopsOnlyTheAddressedGame()
    {
        var other = Guid.NewGuid();
        _games.Create(other);
        Create((a, _) => Register("Commands.Fail", _ => new Run(() =>
        {
            a["Position"] = new Vector(10, 0);
            throw new IOException();
        })));
        void Execute(string name) => _games.Execute(_game, "A", name, _a);
        Assert.ThrowsAny<Exception>(() => Execute("Unknown"));
        var previous = Tick();
        Assert.Throws<IOException>(() => Execute("Fail"));
        Assert.Same(previous, _games.State(_game));
        Assert.Throws<InvalidOperationException>(() => Tick());
        Assert.Throws<InvalidOperationException>(() => Execute("Move"));
        Assert.Equal(1, _games.Advance(other).Number);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedMoveDoesNotPublishPositionOrConsumeSegment(bool immediate)
    {
        Create((a, _) =>
        {
            Register("Commands.QuickMove", _ => new Run(() =>
            {
                ((Vector)a["Position"]).Coordinates[0] = 3;
                throw new IOException();
            }));
            Register("Battle.IsMovement", args => args[0] is "Move" or "QuickMove");
            Register("ExceptionHandler", _ => new EmptyCommand());
        });
        if (immediate) _games.Execute(_game, "A", "QuickMove", _a);
        var result = immediate ? Tick(Order("Move")) : Tick(Order("QuickMove"), Order("Move"));
        if (!immediate) Assert.Equal(OrderStatus.Rejected, result.Orders[0].Status);
        Assert.Equal(OrderStatus.Executed, result.Orders.Last().Status);
        Assert.Equal(new Vector(1, 0), result.Positions[_a]);
    }

    [Theory]
    [InlineData("Commands.Move")]
    [InlineData("Macro.Rotate")]
    [InlineData("Commands.Dash")]
    public void RejectsMultipleMovementStepsBeforePublishing(string second)
    {
        Assert.Throws<InvalidOperationException>(() => Create((_, _) =>
        {
            Register("Battle.IsMovement", args => args[0] is "Move" or "Dash");
            Register("Specs.Move", _ => new[] { "Commands.Move", second });
            Register("Specs.Rotate", _ => new[] { "Commands.Move" });
        }));
        Assert.Throws<KeyNotFoundException>(() => _games.State(_game));
    }

    [Fact]
    public void OrdinaryAndInjectedQueueCommandsBothReportSuccessfulWork()
    {
        int ready = 0, executions = 0;
        Create((_, _) =>
        {
            var queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
            var command = new Run(() => executions++);
            var injectable = Ioc.Resolve<CommandInjectableCommand>("Commands.CommandInjectable");
            injectable.Inject(command);
            queue.Enqueue(command);
            queue.Enqueue(injectable);
            Register("Battle.Evaluate", args =>
            {
                if (((BattleChange)args[0]).Kind == BattleChangeKind.Ready) ready++;
                return BattleOutcome.InProgress;
            });
        });
        Tick();
        Assert.Equal(2, executions);
        Assert.Equal(2, ready);
    }

    [Fact]
    public void ContactUsesExplicitRosterWhenTargetHasNoOwner()
    {
        Create((_, b) =>
        {
            b.Remove("Owner");
            b["Fleet"] = "blue";
            Register("Battle.Participants", _ => new Dictionary<string, string> { ["A"] = "A", ["blue"] = "B" });
        });
        Tick(Order("Fire"));
        Assert.Equal("A", Tick().Winner);
    }

    [Fact]
    public void ADeclaredRotationCannotHideMovementFromTheTick()
    {
        Create((_, _) =>
        {
            Register("Game.Action.Key", args => args[0] is "Rotate" ? "Macro.Rotate" : $"Commands.{args[0]}");
            Register("Specs.Rotate", _ => new[] { "Commands.Move" });
        });
        var result = Tick(Order("Rotate"), Order("Start", "Rotate"), Order("Move"));
        Assert.Equal([OrderStatus.Rejected, OrderStatus.Rejected, OrderStatus.Executed],
            result.Orders.Select(o => o.Status));
        Assert.Equal(new Vector(1, 0), result.Positions[_a]);
        Assert.Equal(new Vector(1, 0), Tick().Positions[_a]);
    }

    [Fact]
    public void MissingSpecRejectsOnlyTheMisconfiguredAction()
    {
        Create((_, _) => Register("Game.Action.Key", args =>
            args[0] is "Move" ? "Macro.Move" : $"Commands.{args[0]}"));
        var result = Tick(Order("Move"), Order("Rotate"));
        Assert.IsType<ArgumentException>(Assert.Single(result.Rejections));
        Assert.Equal(OrderStatus.Executed, result.Orders[1].Status);
        Assert.Equal(new Vector(0, 0), result.Positions[_a]);
    }

    [Fact]
    public void IndependentMacroFailureRestoresPositionAndDoesNotPublishAContinuation()
    {
        var other = Guid.NewGuid();
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        Queue<ICommand> queue = null!;
        int errors = 0;
        Create((_, _) => { });
        _games.Create(other, () =>
        {
            var ship = Add(_a, "A", 0);
            Add(_b, "B", 2);
            queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
            Register("Authorization.GetPermissions", _ => new Dictionary<string, IEnumerable<string>> { ["*"] = ["*"] });
            Register("Game.Action.Key", args => args[0] is "Move" ? "Macro.Move" : $"Commands.{args[0]}");
            Register("Specs.Move", _ => new[] { "Commands.Move", "Commands.RejectAfterWrite" });
            Register("Commands.RejectAfterWrite", args => new Run(() =>
            {
                Assert.Same(ship, args[0]);
                Assert.Equal(new Vector(1, 0), ship["Position"]);
                throw new IOException();
            }));
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.IsType<IOException>(args[0]);
                Assert.Equal(new Vector(0, 0), ship["Position"]);
                errors++;
            }));
        });
        Assert.Equal(new Vector(1, 0), Tick(Order("Move")).Positions[_a]);
        var result = _games.Advance(other, Order("Move"), Order("Start", "Move"));
        Assert.Equal(OrderStatus.Rejected, result.Orders[0].Status);
        Assert.Equal(new Vector(0, 0), result.Positions[_a]);
        Assert.Equal(new Vector(0, 0), _games.Advance(other).Positions[_a]);
        Assert.Empty(queue);
        Assert.Equal(2, errors);
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
        Assert.Equal(new Vector(2, 0), Tick(Order("Move")).Positions[_a]);
    }

    [Fact]
    public void ConfiguredMacroUsesFrozenStepsForDirectOrderAndRepeat()
    {
        string[] steps = ["Commands.Move"];
        Create((_, _) =>
        {
            Register("Game.Action.Key", args => args[0] is "Move" ? "Macro.Move" : $"Commands.{args[0]}");
            Register("Specs.Move", _ => steps);
        });
        steps[0] = "Commands.Unknown";
        Assert.Equal(new Vector(1, 0), Tick(Order("Move"), Order("Start", "Move")).Positions[_a]);
        Assert.Equal(new Vector(2, 0), Tick().Positions[_a]);
    }
}
