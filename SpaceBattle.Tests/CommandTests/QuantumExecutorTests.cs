using SpaceBattle.Lib;
using SpaceBattle.Lib.Command;

namespace SpaceBattle.Tests.CommandTests;

public sealed class QuantumExecutorTests : ScopedTest
{
    private sealed class Run(Action action) : ICommand
    {
        public void Execute() => action();
    }

    private static object Current => Ioc.Resolve<object>("IoC.Scope.Current");
    private static void Register(string key, Func<object[], object> factory) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", key, factory).Execute();

    [Fact]
    public void BudgetIsCheckedBeforeTakingTheNextCommandAndRestartsEachTime()
    {
        var clock = new GameChannelTests.ManualClock();
        var caller = Current;
        var scope = GameScopes.Create();
        var queue = new Queue<ICommand>();
        var taken = 0;
        var effects = new List<int>();
        using (GameScopes.Enter(scope))
        {
            Register("Command.Time", _ => TimeSpan.FromSeconds(1));
            Register("Game.Queue.Count", _ => (Func<int>)(() => queue.Count));
            Register("Game.Queue.Take", _ => { taken++; return queue.Dequeue(); });
            QuantumExecutor.Register(clock: clock);
        }
        queue.Enqueue(new Run(() =>
        {
            Assert.Same(scope, Current);
            effects.Add(1);
            clock.Milliseconds = 1000;
        }));
        var second = new Run(() => effects.Add(2));
        queue.Enqueue(second);
        var game = new Game(scope);
        game.Execute();
        Assert.Same(caller, Current);
        Assert.Equal(1, taken);
        Assert.Equal([1], effects);
        Assert.Same(second, Assert.Single(queue));
        clock.Milliseconds = 9000;
        game.Execute();
        Assert.Equal([1, 2], effects);
        Assert.Empty(queue);
        Assert.Same(caller, Current);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 1)]
    [InlineData(7, 2)]
    [InlineData(8, 2)]
    [InlineData(9, 3)]
    public void BudgetAccumulatesAcrossWholeCommands(int budget, int expected)
    {
        var clock = new GameChannelTests.ManualClock();
        var scope = GameScopes.Create();
        var takes = 0;
        using (GameScopes.Enter(scope))
        {
            Register("Command.Time", _ => TimeSpan.FromMilliseconds(budget));
            Register("Game.Queue.Count", _ => (Func<int>)(() => 3 - takes));
            Register("Game.Queue.Take", _ =>
            {
                takes++;
                return new Run(() => clock.Milliseconds += 4);
            });
            QuantumExecutor.Register(clock: clock);
        }
        new Game(scope).Execute();
        Assert.Equal(expected, takes);
        Assert.Equal(expected * 4, clock.Milliseconds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ErrorHandlingBelongsToTheFailedCommandAndRestoresCaller(bool handlerFails)
    {
        var caller = Current;
        var clock = new GameChannelTests.ManualClock();
        var scope = GameScopes.Create();
        var failure = new IOException();
        var failed = new Run(() => throw failure);
        var tail = new Run(() => { });
        var queue = new Queue<ICommand>([failed, tail]);
        var handled = 0;
        using (GameScopes.Enter(scope))
        {
            Register("Command.Time", _ => TimeSpan.FromMilliseconds(10));
            Register("Game.Queue.Count", _ => (Func<int>)(() => queue.Count));
            Register("Game.Queue.Take", _ => queue.Dequeue());
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.Same(scope, Current);
                Assert.Same(failure, args[0]);
                Assert.Same(failed, args[1]);
                handled++;
                clock.Milliseconds += 10;
                if (handlerFails) throw new InvalidOperationException();
            }));
            QuantumExecutor.Register(clock: clock);
        }
        var game = new Game(scope);
        if (handlerFails) Assert.Throws<InvalidOperationException>(game.Execute);
        else game.Execute();
        Assert.Equal(1, handled);
        Assert.Same(tail, Assert.Single(queue));
        Assert.Same(caller, Current);
    }

    [Fact]
    public void OnlyTheConfiguredGameYieldsAfterOneWholeMacro()
    {
        var games = new LocalGames(() => Register("Command.Time", _ => TimeSpan.FromMinutes(1)));
        var effects = new List<string>();
        Game Create(string name, bool limited)
        {
            Game game = null!;
            games.Create(Guid.NewGuid(), () =>
            {
                if (limited) QuantumExecutor.Register(1);
                game = new Game(Current);
                var queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
                queue.Enqueue(new MacroCommand([new Run(() => effects.Add(name + "1")),
                    new Run(() => effects.Add(name + "2"))]));
                queue.Enqueue(new Run(() => effects.Add(name + "3")));
            });
            return game;
        }
        var a = Create("A", false);
        var b = Create("B", true);
        b.Execute();
        a.Execute();
        Assert.Equal(["B1", "B2", "A1", "A2", "A3"], effects);
        b.Execute();
        Assert.Equal("B3", effects.Last());
    }

    [Fact]
    public void AFailedRegistrationCannotSilentlyReplaceTheGamesPolicy()
    {
        var caller = Current;
        var scope = GameScopes.Create();
        using (GameScopes.Enter(scope))
            Register("Server.Quantum", _ => throw new IOException());
        Assert.Throws<IOException>(new Game(scope).Execute);
        Assert.Same(caller, Current);
    }
}
