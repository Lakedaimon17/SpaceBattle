using SpaceBattle.Lib;
using SpaceBattle.Lib.Command;

namespace SpaceBattle.Tests;

public sealed class BattleConfigurationTests : ScopedTest
{
    private readonly LocalGames _games = new();
    private readonly Guid _a = Guid.NewGuid(), _b = Guid.NewGuid();
    private readonly Guid _ship = Guid.NewGuid(), _enemy = Guid.NewGuid();

    private sealed class Run(Action action) : ICommand
    {
        public void Execute() => action();
    }

    private sealed class ExternalMotion(IDictionary<string, object> data) : IMovingObject
    {
        public Vector Position
        {
            get => (Vector)data["Location"];
            set => data["Location"] = value;
        }

        public Vector Velocity => new(1, 0);
    }

    private static void Register(string key, Func<object[], object> factory) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", key, factory).Execute();

    private static Dictionary<string, object> Ship(string owner = "A", int x = 0) => new()
    {
        ["Owner"] = owner, ["Type"] = "Ship", ["Position"] = new Vector(x, 0),
        ["Velocity"] = new Vector(1, 0), ["Angle"] = new Angle(0, 8), ["Radius"] = .25
    };

    private static void Add(Guid id, IDictionary<string, object> item) =>
        Ioc.Resolve<ICommand>("Game.Registry.Add", id, item).Execute();

    private void Create(Guid id, IDictionary<string, object> ship, Action? configure = null)
    {
        _games.Create(id, () =>
        {
            Register("Authorization.GetPermissions", _ => new Dictionary<string, IEnumerable<string>> { ["*"] = ["*"] });
            Add(_ship, ship);
            Add(_enemy, Ship("B", 2));
            configure?.Invoke();
        });
    }

    private LocalOrder Order(string action, params object[] parameters) => new("A", action, _ship, parameters);

    [Fact]
    public void AlternativeAdapterSupportsImmediateMoveWithoutRawPosition()
    {
        var item = new Dictionary<string, object> { ["Location"] = new Vector(0, 0) };
        _games.Create(_a, () =>
        {
            Add(_ship, item);
            Register("Authorization.GetPermissions", _ => new Dictionary<string, IEnumerable<string>> { ["*"] = ["*"] });
            Register("Adapters.IMovingObject", args => new ExternalMotion((IDictionary<string, object>)args[0]));
        });
        _games.Execute(_a, "A", "Move", _ship);
        _games.Execute(_a, "A", "Move", _ship);
        Assert.Equal(new Vector(2, 0), item["Location"]);
    }

    [Fact]
    public void IndependentMotionRuleRollsBackActualPositionBeforeHandlerAndStopsRepeat()
    {
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        var item = Ship();
        item["Location"] = item["Position"];
        item.Remove("Position");
        int handled = 0;
        Create(_a, Ship());
        Create(_b, item, () =>
        {
            Register("Adapters.IMovingObject", args => new ExternalMotion((IDictionary<string, object>)args[0]));
            Register("Battle.Position.Read", args =>
            {
                var obj = (IDictionary<string, object>)args[0];
                return obj[ReferenceEquals(obj, item) ? "Location" : "Position"];
            });
            Register("Game.Action.Key", args => args[0] is "Move" ? "Macro.Move" : $"Commands.{args[0]}");
            Register("Specs.Move", _ => new[] { "Commands.Move", "Commands.Audit" });
            Register("Commands.Audit", args => new Run(() =>
            {
                Assert.Same(item, args[0]);
                Assert.Equal(new Vector(1, 0), item["Location"]);
                throw new IOException();
            }));
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.IsType<IOException>(args[0]);
                Assert.Equal(new Vector(0, 0), item["Location"]);
                handled++;
            }));
        });
        _games.Execute(_b, "A", "Move", _ship);
        Assert.Equal(new Vector(1, 0), _games.Advance(_a, Order("Move")).Positions[_ship]);
        var first = _games.Advance(_b, Order("Move"), Order("Start", "Move"));
        Assert.Equal(OrderStatus.Rejected, first.Orders[0].Status);
        Assert.Equal(new Vector(0, 0), _games.Advance(_b).Positions[_ship]);
        Assert.False(item.ContainsKey("repeatableMove"));
        _games.Advance(_b);
        Assert.Equal(3, handled);
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
        Assert.Equal(new Vector(2, 0), _games.Advance(_a, Order("Move")).Positions[_ship]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HitFailureReachesHandlerOnceAndOnlyCommittedHitsAreReported(bool rethrow)
    {
        int handled = 0, hits = 0, attempts = 0;
        var error = new IOException();
        var failed = new Run(() => throw error);
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        var earlier = Guid.NewGuid();
        Create(_a, Ship(), () =>
        {
            Add(earlier, Ship("B", 1));
            Register("Battle.Hit", args => ++attempts == 1 ? failed :
                new DestroyObjectsCommand((Guid)args[0], (Guid)args[1]));
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.Same(error, args[0]);
                Assert.Same(failed, args[1]);
                handled++;
                if (rethrow) throw error;
            }));
            Register("Battle.Evaluate", args =>
            {
                if (((BattleChange)args[0]).Kind == BattleChangeKind.Hit) hits++;
                return BattleOutcome.InProgress;
            });
        });
        Create(_b, Ship());
        var previous = _games.Advance(_a, Order("Fire"));
        if (rethrow)
        {
            Assert.Same(error, Assert.Throws<IOException>(() => _games.Advance(_a)));
            Assert.Same(previous, _games.State(_a));
            Assert.Throws<InvalidOperationException>(() => _games.Advance(_a));
            Assert.Equal(0, hits);
        }
        else
        {
            var result = _games.Advance(_a);
            Assert.Contains(earlier, result.Positions.Keys);
            Assert.DoesNotContain(_enemy, result.Positions.Keys);
            Assert.Equal(1, hits);
            Assert.Equal(2, attempts);
        }
        Assert.Equal(1, handled);
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
        Assert.Equal(new Vector(1, 0), _games.Advance(_b, Order("Move")).Positions[_ship]);
    }

    [Fact]
    public void HandledMissDoesNotPublishAHitOrSpendTheProjectile()
    {
        var changes = new List<BattleChangeKind>();
        Create(_a, Ship(), () =>
        {
            Register("Battle.Hit", _ => new Run(() => throw new IOException()));
            Register("ExceptionHandler", _ => new EmptyCommand());
            Register("Battle.Evaluate", args =>
            {
                changes.Add(((BattleChange)args[0]).Kind);
                return BattleOutcome.InProgress;
            });
        });
        var fired = _games.Advance(_a, Order("Fire"));
        var projectile = Assert.Single(fired.Positions.Keys.Except([_ship, _enemy]));
        changes.Clear();
        var next = _games.Advance(_a);
        Assert.Equal([BattleChangeKind.Ready, BattleChangeKind.Contacts], changes);
        Assert.Equal(3, next.Positions.Count);
        Assert.Equal(new Vector(2, 0), next.Positions[projectile]);
    }

    [Fact]
    public void TerminalReleaseAllowsReusingTheSurvivorWithoutItsRepeat()
    {
        var ship = Ship();
        Create(_a, ship);
        _games.Advance(_a, Order("Fire"), Order("Start", "Move"));
        Assert.Equal("A", _games.Advance(_a).Winner);
        Create(_b, ship);
        Assert.False(ship.ContainsKey("repeatableMove"));
        Assert.Equal(new Vector(1, 0), _games.Advance(_b).Positions[_ship]);
    }

    [Fact]
    public void NewMacroUsesFrozenStepsAndAPluginOnlyInTheConfiguredGame()
    {
        var ship = Ship();
        var calls = new List<int>();
        string[] steps = ["Plugin.Observe", "Commands.Move"];
        Create(_a, Ship());
        Create(_b, ship, () =>
        {
            Register("Game.Macro.Roots", _ => new[] { "Macro.Move", "Macro.Rotate", "Macro.Glide" });
            Register("Specs.Glide", _ => steps);
            Register("Game.Action.Key", args => args[0] is "Glide" ? "Macro.Glide" : $"Commands.{args[0]}");
            Register("Battle.IsMovement", args => args[0] is "Glide" or "Move");
            Register("Frozen.Glide", _ => Ioc.Resolve<string[]>("Game.Macro.Steps", "Specs.Glide"));
            Register("Macro.Glide", new CreateMacroCommandStrategy("Frozen.Glide").Resolve);
            Register("Plugin.Observe", args => new Run(() =>
            {
                Assert.Same(ship, args[0]);
                Assert.Equal(17, args[1]);
                calls.Add(((Vector)ship["Position"]).Coordinates[0]);
            }));
        });
        steps[0] = "Commands.Unknown";
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        Assert.Single(_games.Advance(_a, Order("Glide", 17)).Rejections);
        _games.Advance(_b, Order("Glide", 17), Order("Start", "Glide", 17));
        Assert.Equal(new Vector(2, 0), _games.Advance(_b).Positions[_ship]);
        Assert.Equal([0, 1], calls);
        Assert.Equal(new Vector(1, 0), _games.Advance(_a, Order("Move")).Positions[_ship]);
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
    }

    [Fact]
    public void SharedObjectIsRejectedUntilReleaseIncludingAcrossCatalogs()
    {
        var shared = Ship();
        Create(_a, shared);
        _games.Advance(_a, Order("Start", "Move"));
        Assert.Throws<InvalidOperationException>(() => Create(_b, shared));
        var nested = new LocalGames();
        Assert.Throws<InvalidOperationException>(() => nested.Create(_b, () => Add(_ship, shared)));
        Assert.Equal(new Vector(1, 0), _games.Advance(_a).Positions[_ship]);
        _games.Finish(_a);
        Create(_b, shared);
        Assert.False(shared.ContainsKey("repeatableMove"));
        _games.Advance(_b, Order("Start", "Move"));
        Assert.Equal(new Vector(2, 0), _games.Advance(_b).Positions[_ship]);
    }

    [Fact]
    public void DirectRegistryCommandCannotBypassAnActiveBinding()
    {
        var shared = Ship();
        Create(_a, shared);
        Assert.Throws<InvalidOperationException>(() => _games.Create(_b, () =>
            new AddObjectToRegistryCommand(Guid.NewGuid(), shared).Execute()));
        _games.Finish(_a);
        _games.Finish(_a);
        Create(_b, shared);
        Assert.Equal(0, _games.State(_b).Number);
    }

    [Fact]
    public void ExternalStepUsesOnlyPositionAndRestoresItWhenTheStepFails()
    {
        var ship = Ship();
        ship.Remove("Velocity");
        Create(_a, ship, () =>
        {
            Register("Game.Action.Key", args => args[0] is "Jump" ? "Plugin.Jump" : $"Commands.{args[0]}");
            Register("Battle.IsMovement", args => args[0] is "Move" or "Jump");
            Register("Plugin.Jump", args => new Run(() =>
            {
                var target = (IDictionary<string, object>)args[0];
                target["Position"] = new Vector(5, 0);
                if ((bool)args[1]) throw new IOException();
            }));
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.IsType<IOException>(args[0]);
                Assert.Equal(new Vector(0, 0), ship["Position"]);
            }));
        });
        var result = _games.Advance(_a, Order("Jump", true), Order("Jump", false), Order("Jump", false));
        Assert.Equal([OrderStatus.Rejected, OrderStatus.Executed, OrderStatus.Deferred],
            result.Orders.Select(o => o.Status));
        Assert.Equal(new Vector(5, 0), result.Positions[_ship]);
    }

    [Fact]
    public void FailedSetupAndDeletionReleaseTheObject()
    {
        var shared = Ship();
        Assert.Throws<IOException>(() => Create(_a, shared, () => throw new IOException()));
        Create(_a, shared, () =>
        {
            Assert.Throws<InvalidOperationException>(() => Add(Guid.NewGuid(), shared));
            Register("Commands.Leave", _ => Ioc.Resolve<ICommand>("Game.Registry.Delete", _ship));
        });
        _games.Advance(_a, Order("Leave"));
        Create(_b, shared);
        Assert.Equal(new Vector(1, 0), _games.Advance(_b, Order("Move")).Positions[_ship]);
    }

    [Theory]
    [InlineData("Rotate")]
    [InlineData("SideStep")]
    public void UndeclaredMovementIsRejectedBeforeBuildingEitherStep(string action)
    {
        int built = 0;
        Create(_a, Ship(), () =>
        {
            Register("Game.Action.Key", args => Equals(args[0], action) ? "Commands.Move" : $"Commands.{args[0]}");
            Register("Commands.Move", args =>
            {
                built++;
                return new MoveCommand(Ioc.Resolve<IMovingObject>("Adapters.IMovingObject", args[0]));
            });
        });
        var result = _games.Advance(_a, Order(action), Order("Start", action), Order("Move"));
        Assert.Equal([OrderStatus.Rejected, OrderStatus.Rejected, OrderStatus.Executed],
            result.Orders.Select(o => o.Status));
        Assert.Equal(1, built);
        Assert.Equal(new Vector(1, 0), _games.Advance(_a).Positions[_ship]);
    }

    [Fact]
    public void DeclaredAliasSharesTheMovementLimitWithOrdersAndRepeats()
    {
        Create(_a, Ship(), () =>
        {
            Register("Game.Action.Key", args => args[0] is "Dash" ? "Commands.Move" : $"Commands.{args[0]}");
            Register("Battle.IsMovement", args => args[0] is "Dash" or "Move");
        });
        var first = _games.Advance(_a, Order("Start", "Dash"), Order("Move"), Order("Dash"));
        Assert.Equal(OrderStatus.Deferred, first.Orders.Last().Status);
        Assert.Equal(new Vector(2, 0), _games.Advance(_a).Positions[_ship]);
        Assert.Equal(new Vector(3, 0), _games.Advance(_a).Positions[_ship]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void InvalidShotDimensionRejectsBothOrdersWithoutStoppingGame(int dimension)
    {
        var ship = Ship();
        ship["Position"] = new Vector(new int[dimension]);
        Create(_a, ship);
        var first = _games.Advance(_a, Order("Fire"), Order("Start", "Fire"));
        Assert.All(first.Orders, o => Assert.Equal(OrderStatus.Rejected, o.Status));
        Assert.Equal(2, first.Positions.Count);
        ship["Position"] = new Vector(0, 0);
        Assert.Equal(2, _games.Advance(_a).Positions.Count);
        _games.Advance(_a, Order("Fire"));
        Assert.Equal("A", _games.Advance(_a).Winner);
    }
}
