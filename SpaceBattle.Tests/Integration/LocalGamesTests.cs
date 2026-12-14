using SpaceBattle.Lib;
using SpaceBattle.Lib.Command;

namespace SpaceBattle.Tests;

public class LocalGamesTests : ScopedTest
{
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _shipId = Guid.NewGuid();
    private const string Player = "pilot";

    private static Dictionary<string, object> Ship() => new()
    {
        ["Position"] = new Vector(0, 0),
        ["Velocity"] = new Vector(1, 0)
    };

    private void Seed(IDictionary<string, object> ship)
    {
        Ioc.Resolve<ICommand>("Game.Registry.Add", _shipId, ship).Execute();
        Register("Authorization.GetPermissions", args => (string)args[0] == Player
            ? new Dictionary<string, IEnumerable<string>> { [_shipId.ToString()] = ["*"] }
            : new Dictionary<string, IEnumerable<string>>());
    }

    private static void Register(string key, Func<object[], object> factory) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", key, factory).Execute();

    private sealed class Run(Action action) : ICommand
    {
        public void Execute() => action();
    }

    // A module supplied by one game. Its name and implementation are unknown to LocalGames.
    private sealed class BoostRule : ICommand
    {
        public void Execute() => Register("Commands.Move", args =>
        {
            var moving = Ioc.Resolve<IMovingObject>("Adapters.IMovingObject", args[0]);
            var steps = (int)args[1];
            return Ioc.Resolve<ICommand>("Commands.Macro",
                Enumerable.Range(0, steps).Select(_ => (ICommand)new MoveCommand(moving)).ToArray());
        });
    }

    [Fact]
    public void SameOrderAndObjectIdUseGameRulesAndSurviveFinishingAnotherGame()
    {
        var games = new LocalGames(() => Register("Commands.Mark", args =>
            new Run(() => ((IDictionary<string, object>)args[0])["Mark"] = args[1])));
        var a = Ship();
        var b = Ship();
        games.Create(_a, () => Seed(a));
        games.Create(_b, () =>
        {
            Seed(b);
            new BoostRule().Execute();
        });

        games.Execute(_a, Player, "Move", _shipId, 3);
        games.Execute(_b, Player, "Move", _shipId, 3);
        games.Execute(_a, Player, "Move", _shipId, 3);
        Assert.Equal(new Vector(2, 0), a["Position"]);
        Assert.Equal(new Vector(3, 0), b["Position"]);
        games.Execute(_a, Player, "Mark", _shipId, "A");
        games.Execute(_b, Player, "Mark", _shipId, "B");
        Assert.Equal("A", a["Mark"]);
        Assert.Equal("B", b["Mark"]);

        games.Finish(_a);
        Assert.Throws<KeyNotFoundException>(() => games.Execute(_a, Player, "Move", _shipId));
        games.Execute(_b, Player, "Move", _shipId, 3);
        Assert.Equal(new Vector(6, 0), b["Position"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NestedOrderRestoresBWhenActionOrItsHandlerThrows(bool handlerFails)
    {
        var games = new LocalGames();
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        var factoryError = new FormatException("factory");
        var actionError = new InvalidOperationException("action");
        var handlerError = new ApplicationException("handler");
        object? scopeA = null;
        object? scopeB = null;
        games.Create(_a, () =>
        {
            Seed(Ship());
            scopeA = Ioc.Resolve<object>("IoC.Scope.Current");
            Register("Commands.FaultyFactory", _ => throw factoryError);
            Register("Commands.Fail", _ => new Run(() =>
            {
                Assert.Same(scopeA, Ioc.Resolve<object>("IoC.Scope.Current"));
                throw actionError;
            }));
            if (handlerFails)
                Register("ExceptionHandler", args => new Run(() =>
                {
                    Assert.Same(scopeA, Ioc.Resolve<object>("IoC.Scope.Current"));
                    Assert.Same(actionError, args[0]);
                    throw handlerError;
                }));
        });
        games.Create(_b, () =>
        {
            Seed(Ship());
            scopeB = Ioc.Resolve<object>("IoC.Scope.Current");
            Register("Commands.Nested", _ => new Run(() =>
            {
                Assert.Same(factoryError, Assert.Throws<FormatException>(() =>
                    games.Execute(_a, Player, "FaultyFactory", _shipId)));
                Assert.Same(scopeB, Ioc.Resolve<object>("IoC.Scope.Current"));

                var error = Record.Exception(() => games.Execute(_a, Player, "Fail", _shipId));
                Assert.Same(handlerFails ? (Exception)handlerError : actionError, error);
                Assert.Same(scopeB, Ioc.Resolve<object>("IoC.Scope.Current"));
            }));
        });

        games.Execute(_b, Player, "Nested", _shipId);
        Assert.NotSame(scopeA, scopeB);
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
    }

    [Fact]
    public void FailedSetupAndRejectedOrdersLeaveTheCallerAndGameIntact()
    {
        var games = new LocalGames();
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        var ship = Ship();
        Assert.Throws<InvalidOperationException>(() =>
            games.Create(_a, () => throw new InvalidOperationException()));
        Assert.Throws<KeyNotFoundException>(() => games.Execute(_a, Player, "Move", _shipId));
        games.Create(_a, () => Seed(ship));
        Assert.Throws<ArgumentException>(() => games.Create(_a));
        Assert.Throws<UnauthorizedAccessException>(() => games.Execute(_a, "other", "Move", _shipId));
        Assert.ThrowsAny<Exception>(() => games.Execute(_a, Player, "Unknown", _shipId));
        Assert.Equal(new Vector(0, 0), ship["Position"]);
        games.Create(_b);
        Assert.Throws<UnauthorizedAccessException>(() => games.Execute(_b, Player, "Move", _shipId));
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
    }

    [Fact]
    public void SharedModuleCanOverrideABuiltInRuleAndRunOnTheCallingThread()
    {
        var games = new LocalGames(() => Register("Commands.Move", args =>
            new Run(() => ((IDictionary<string, object>)args[0])["Thread"] = Environment.CurrentManagedThreadId)));
        var ship = Ship();
        games.Create(_a, () => Seed(ship));

        Exception? failure = null;
        var worker = new Thread(() => failure = Record.Exception(() =>
        {
            var previous = Ioc.Resolve<object>("IoC.Scope.Current");
            games.Execute(_a, Player, "Move", _shipId);
            Assert.Same(previous, Ioc.Resolve<object>("IoC.Scope.Current"));
        }));
        worker.Start();
        worker.Join();
        Assert.Null(failure);
        Assert.Equal(worker.ManagedThreadId, ship["Thread"]);
        Assert.Equal(new Vector(0, 0), ship["Position"]);
    }

    [Fact]
    public void QueuesAndSnapshotsBelongToTheAddressedGame()
    {
        var games = new LocalGames();
        var effects = new List<string>();
        object? scopeA = null;
        object? scopeB = null;
        void Configure(string name)
        {
            Seed(Ship());
            Register("Command.Time", _ => TimeSpan.FromSeconds(1));
            var queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
            queue.Enqueue(new Run(() => effects.Add(name)));
        }
        games.Create(_a, () =>
        {
            Configure("A");
            scopeA = Ioc.Resolve<object>("IoC.Scope.Current");
            new SnapshotPositionsCommand().Execute();
        });
        games.Create(_b, () =>
        {
            Configure("B");
            scopeB = Ioc.Resolve<object>("IoC.Scope.Current");
            Assert.Empty(Ioc.Resolve<Dictionary<Guid, Vector>>("Collision.Snapshot"));
        });
        new Game(scopeB!).Execute();
        Assert.Equal(["B"], effects);
        new Game(scopeA!).Execute();
        Assert.Equal(["B", "A"], effects);
        using var entered = GameScopes.Enter(scopeA!);
        Assert.Contains(_shipId, Ioc.Resolve<Dictionary<Guid, Vector>>("Collision.Snapshot"));
    }
}
