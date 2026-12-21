using SpaceBattle.Lib;
using SpaceBattle.Lib.Command;

namespace SpaceBattle.Tests;

public sealed class BattleLifetimeTests : ScopedTest
{
    private readonly LocalGames _games = new();
    private readonly Guid _a = Guid.NewGuid(), _b = Guid.NewGuid();
    private readonly Guid _ship = Guid.NewGuid(), _enemy = Guid.NewGuid();
    private readonly Dictionary<string, object> _first = Ship("A", 0), _second = Ship("B", 2);

    private sealed class Run(Action action) : ICommand
    {
        public void Execute() => action();
    }

    private static Dictionary<string, object> Ship(string owner, int x) => new()
    {
        ["Owner"] = owner, ["Type"] = "Ship", ["Position"] = new Vector(x, 0),
        ["Velocity"] = new Vector(1, 0), ["Angle"] = new Angle(0, 8),
        ["AngularVelocity"] = new Angle(1, 8), ["Radius"] = .25
    };

    private static void Register(string key, Func<object[], object> factory) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", key, factory).Execute();

    private void Create(Guid id, Action? configure = null)
    {
        _games.Create(id, () =>
        {
            Register("Authorization.GetPermissions", _ => new Dictionary<string, IEnumerable<string>> { ["*"] = ["*"] });
            Ioc.Resolve<ICommand>("Game.Registry.Add", _ship, _first).Execute();
            Ioc.Resolve<ICommand>("Game.Registry.Add", _enemy, _second).Execute();
            configure?.Invoke();
        });
    }

    private LocalOrder Order(string action, params object[] parameters) => new("A", action, _ship, parameters);

    [Theory]
    [InlineData("finish")]
    [InlineData("advance")]
    [InlineData("immediate")]
    [InlineData("setup")]
    public void SavedQuantumCannotRunAfterShutdown(string path)
    {
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        Game quantum = null!;
        Queue<ICommand> queue = null!;
        ICommand move = null!;
        void Configure()
        {
            quantum = new Game(Ioc.Resolve<object>("IoC.Scope.Current"));
            Register("Command.Time", _ => TimeSpan.FromSeconds(1));
            Register("Commands.Fail", _ => new Run(() => throw new IOException()));
            queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
            move = Ioc.Resolve<ICommand>("Commands.Move", _first);
            queue.Enqueue(move);
            if (path == "setup") throw new IOException();
        }

        if (path == "setup") Assert.Throws<IOException>(() => Create(_a, Configure));
        else Create(_a, Configure);
        if (path == "advance") Assert.Throws<IOException>(() => _games.Advance(_a, Order("Fail")));
        if (path == "immediate") Assert.Throws<IOException>(() => _games.Execute(_a, "A", "Fail", _ship));
        if (path is "advance" or "immediate")
        {
            quantum.Execute();
            Assert.Equal(_games.State(_a).Positions[_ship], _first["Position"]);
            Assert.Throws<InvalidOperationException>(() => _games.Advance(_a));
        }

        _games.Finish(_a);
        Create(_b);
        Assert.Empty(queue);
        queue.Enqueue(move);
        quantum.Execute();
        Assert.Equal(new Vector(0, 0), _games.Advance(_b).Positions[_ship]);
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
    }

    [Theory]
    [InlineData("finish")]
    [InlineData("setup")]
    [InlineData("victory")]
    public void NonActionFieldsSurviveCleanupAndOriginalResultIsPreserved(string path)
    {
        _first["repeatableBonus"] = 1;
        var error = new IOException("setup");
        if (path == "setup")
            Assert.Same(error, Assert.Throws<IOException>(() => Create(_a, () => throw error)));
        else
        {
            Create(_a);
            if (path == "victory")
            {
                _games.Advance(_a, Order("Fire"));
                Assert.Equal("A", _games.Advance(_a).Winner);
            }
            else _games.Finish(_a);
        }

        Assert.Throws<KeyNotFoundException>(() => _games.State(_a));
        Assert.Equal(1, _first["repeatableBonus"]);
        Create(_b);
        Assert.Equal(2, _games.State(_b).Positions.Count);
    }

    [Fact]
    public void TeardownIsIndependentOfTheStopRuleAndRetiresOldShells()
    {
        Create(_a, () => Register("Actions.Stop", _ => new Run(() => throw new IOException())));
        _games.Advance(_a, Order("Start", "Move"));
        var old = Assert.IsAssignableFrom<ICommand>(_first["repeatableMove"]);
        _games.Finish(_a);
        Create(_b);
        _games.Advance(_b, Order("Start", "Move"));
        Assert.NotSame(old, _first["repeatableMove"]);
        old.Execute();
        Assert.Equal(new Vector(1, 0), _games.Advance(_b).Positions[_ship]);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("stop")]
    [InlineData("after")]
    public void FailedSecondRemovalRestoresBothRepeatsBeforeHandler(string failure)
    {
        var error = new IOException("target");
        var handled = 0;
        var hits = 0;
        var shot = Guid.Empty;
        object flight = null!, rotation = null!;
        Queue<ICommand> queue = null!;
        Create(_a, () =>
        {
            queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
            if (failure == "stop")
                Register("Actions.Stop", args => ReferenceEquals(args[0], _second)
                    ? new Run(() => throw error)
                    : new StopCommand((IDictionary<string, object>)args[0], (string)args[1]));
            else
                Register("Game.Registry.Delete", args => new Run(() =>
                {
                    var id = (Guid)args[0];
                    if (id != _enemy || failure == "after") new DeleteObjectFromRegistryCommand(id).Execute();
                    if (id == _enemy) throw error;
                }));
            Register("Battle.Evaluate", args =>
            {
                if (((BattleChange)args[0]).Kind == BattleChangeKind.Hit) hits++;
                return BattleOutcome.InProgress;
            });
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.Same(error, args[0]);
                Assert.IsType<DestroyObjectsCommand>(args[1]);
                var projectile = Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", shot);
                Assert.Same(_second, Ioc.Resolve<object>("Game.Registry.GetObject", _enemy));
                Assert.Equal(shot, projectile["Game.Registry.Binding"]);
                Assert.Equal(_enemy, _second["Game.Registry.Binding"]);
                Assert.Same(flight, projectile["repeatableMove"]);
                Assert.Same(rotation, _second["repeatableRotate"]);
                handled++;
            }));
        });

        var first = _games.Advance(_a, Order("Fire"), new LocalOrder("B", "Start", _enemy, "Rotate"));
        shot = Assert.Single(first.Positions.Keys.Except([_ship, _enemy]));
        flight = queue.Peek();
        rotation = _second["repeatableRotate"];
        var second = _games.Advance(_a);
        Assert.Equal(1, handled);
        Assert.Equal(2, second.Number);
        Assert.Equal(new Vector(2, 0), second.Positions[shot]);
        Assert.Contains(_enemy, second.Positions.Keys);
        Assert.Equal(new object[] { flight, rotation }, queue.Cast<object>());
        Assert.Equal(new Vector(4, 0), _games.Advance(_a).Positions[shot]);
        Assert.Equal(new Angle(2, 8), _second["Angle"]);
        Assert.Equal(0, hits);
    }
}
