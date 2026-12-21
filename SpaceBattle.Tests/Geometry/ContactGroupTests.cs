using SpaceBattle.Lib;
using SpaceBattle.Lib.Command;

namespace SpaceBattle.Tests;

public sealed class ContactGroupTests : ScopedTest
{
    private sealed class Run(Action action) : ICommand
    {
        public void Execute() => action();
    }

    private static void Register(string key, Func<object[], object> factory) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", key, factory).Execute();

    private static Guid Id(int n) => new(n, 0, 0, new byte[8]);
    private static readonly CollisionTable Table = CollisionTableTests.Prepare(
        new CollisionProfile(1, 4, new CollisionShape(1, 1, new Disc(0, 0, .25))));

    private static Dictionary<string, object> Add(int id, string owner, int x, int? speed = null)
    {
        var item = new Dictionary<string, object>
        {
            ["Type"] = speed.HasValue ? "Projectile" : "Ship", ["Radius"] = .25,
            ["Owner"] = owner, ["Position"] = new Vector(x, 0), ["Velocity"] = new Vector(speed ?? 0, 0)
        };
        Ioc.Resolve<ICommand>("Game.Registry.Add", Id(id), item).Execute();
        if (speed.HasValue) Ioc.Resolve<ICommand>("Actions.Start", item, "Move").Execute();
        return item;
    }

    private static void Duel(int speed, bool reverse)
    {
        void A() { Add(1, "A", -1); Add(3, "A", -1, 4); }
        void B() { Add(2, "B", 1); Add(4, "B", 1, speed); }
        if (reverse) { B(); A(); }
        else { A(); B(); }
    }

    [Theory]
    [InlineData(false, -4)]
    [InlineData(true, -4)]
    [InlineData(false, -3)]
    [InlineData(true, -3)]
    public void EvaluateOnlyAfterTheWholeGroup(bool reverse, int speed)
    {
        var games = new LocalGames(Table.Register);
        games.Create(Id(0), () => Duel(speed, reverse));
        var result = games.Advance(Id(0));
        var contacts = result.Collisions!.Contacts;
        Assert.Equal(375_000, Assert.Single(contacts, c => c.First == Id(2) && c.Second == Id(3)).Time);
        Assert.Equal(speed == -4 ? 375_000 : 500_000,
            Assert.Single(contacts, c => c.First == Id(1) && c.Second == Id(4)).Time);
        Assert.Equal(speed == -4 ? BattleOutcome.Draw : BattleOutcome.Victory("A"), result.Outcome);
        Assert.Equal(speed == -4 ? 0 : 2, result.Positions.Count);
    }

    [Fact]
    public void ReplayingOneFrameDoesNotRepeatReactionsOrEvaluation()
    {
        object common = null!;
        var games = new LocalGames(() =>
        {
            Table.Register();
            common = Ioc.Resolve<object>("IoC.Scope.Current");
        });
        var changes = new List<BattleChange>();
        int reactions = 0;
        games.Create(Id(0), () =>
        {
            Duel(-4, false);
            Register("Battle.Contacts", args =>
            {
                using var scope = GameScopes.Enter(common);
                var contacts = Ioc.Resolve<ICommand>("Battle.Contacts", args);
                return new Run(() => { contacts.Execute(); contacts.Execute(); });
            });
            Register("Battle.Hit", _ => new Run(() => reactions++));
            Register("Battle.Evaluate", args =>
            {
                if (((BattleChange)args[0]).Kind != BattleChangeKind.Ready)
                {
                    Assert.Equal(2, reactions);
                    changes.Add((BattleChange)args[0]);
                }
                return BattleOutcome.InProgress;
            });
        });
        games.Advance(Id(0));
        var group = Assert.Single(changes);
        Assert.Equal(BattleChangeKind.Contacts, group.Kind);
        Assert.Equal(new[] { (Id(3), Id(2)), (Id(4), Id(1)) }, group.Hits);
        Assert.Equal(2, reactions);
    }

    [Fact]
    public void LaterShotPassesEliminatedAndFriendlyTargets()
    {
        var games = new LocalGames(Table.Register);
        games.Create(Id(0), () =>
        {
            Add(1, "A", 3);
            Add(3, "B", 3);
            Add(2, "B", 2);
            Add(4, "A", 0, 4);
            Add(5, "A", 2, 0);
        });
        var result = games.Advance(Id(0));
        Assert.Equal("A", result.Winner);
        Assert.Equal(Id(1), Assert.Single(result.Positions).Key);
    }

    [Fact]
    public void AppearanceInLastStepLimitsContactToTheEndOfTheTick()
    {
        var games = new LocalGames(Table.Register);
        games.Create(Id(0), () =>
        {
            Add(1, "B", 2);
            Ioc.Resolve<Action<ICommand>>("Battle.AfterRepeats")(new Run(() => Add(2, "A", 2, 0)));
        });
        var result = games.Advance(Id(0));
        Assert.Equal(1_000_000, Assert.Single(result.Collisions!.Contacts).Time);
        Assert.Empty(result.Positions);
    }

    [Fact]
    public void TiedShotChoosesLowestEligibleIdAndAllHitsConsumeTheirShots()
    {
        var games = new LocalGames(Table.Register);
        games.Create(Id(0), () =>
        {
            Add(1, "A", 2);
            Add(8, "B", 2);
            Add(5, "B", 2);
            Add(3, "A", 0, 4);
            Add(4, "A", 0, 4);
        });
        var result = games.Advance(Id(0));
        Assert.Equal(new[] { Id(1), Id(8) }, result.Positions.Keys.Order());
    }

    [Fact]
    public void ReusedTargetIdCannotReceiveAContactFromTheOldInstanceInTheSameGroup()
    {
        var games = new LocalGames(Table.Register);
        int hits = 0;
        games.Create(Id(0), () =>
        {
            Duel(-4, false);
            Register("Battle.Hit", args => new Run(() =>
            {
                hits++;
                Assert.Equal(Id(3), args[0]);
                new DestroyObjectsCommand((Guid)args[0], (Guid)args[1]).Execute();
                Ioc.Resolve<ICommand>("Game.Registry.Delete", Id(1)).Execute();
                Add(1, "A", 50);
            }));
        });
        var result = games.Advance(Id(0));
        Assert.Equal(1, hits);
        Assert.Equal(new Vector(50, 0), result.Positions[Id(1)]);
        Assert.Contains(Id(4), result.Positions.Keys);
    }

    [Fact]
    public void UntypedPreparedObjectsAreDetectedWithoutBecomingDuelTargets()
    {
        var games = new LocalGames(Table.Register);
        games.Create(Id(0), () =>
        {
            foreach (int i in new[] { 1, 3 })
                Ioc.Resolve<ICommand>("Game.Registry.Add", Id(i), new Dictionary<string, object>
                {
                    ["Position"] = new Vector(0, 0), ["Shape"] = 0
                }).Execute();
            Add(2, "A", 0, 0);
        });
        var result = games.Advance(Id(0));
        Assert.Equal(3, result.Collisions!.Contacts.Count);
        Assert.Equal(3, result.Positions.Count);
    }

    [Fact]
    public void FailureInSecondHitRestoresBothFlightsBeforeHandler()
    {
        var games = new LocalGames(Table.Register);
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        games.Create(Id(10), () => Duel(-4, false));
        Queue<ICommand> queue = null!;
        ICommand[] flights = null!;
        int attempts = 0, handled = 0, damage = 0;
        var error = new IOException();
        games.Create(Id(0), () =>
        {
            Duel(-4, false);
            queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
            flights = queue.ToArray();
            Register("Battle.Hit", args => new Run(() =>
            {
                Ioc.Resolve<Action<Action>>("Game.Action.RecordUndo")(() => damage--);
                damage++;
                Ioc.Resolve<ICommand>("Game.Registry.Delete", args[0]).Execute();
                if (++attempts == 2) throw error;
                Ioc.Resolve<ICommand>("Game.Registry.Delete", args[1]).Execute();
            }));
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.Same(error, args[0]);
                Assert.Equal(0, damage);
                var registry = Ioc.Resolve<Dictionary<Guid, IDictionary<string, object>>>("Game.Registry");
                Assert.Equal(4, registry.Count);
                Assert.Same(flights[0], registry[Id(3)]["repeatableMove"]);
                Assert.Same(flights[1], registry[Id(4)]["repeatableMove"]);
                handled++;
            }));
        });
        var result = games.Advance(Id(0));
        Assert.Equal(1, handled);
        Assert.Equal(flights, queue.ToArray());
        Assert.False(result.Outcome.IsFinished);
        Assert.Equal(4, result.Positions.Count);
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
        Assert.Equal(BattleOutcome.Draw, games.Advance(Id(10)).Outcome);
        Assert.Equal(new Vector(7, 0), games.Advance(Id(0)).Positions[Id(3)]);
    }
}
