using SpaceBattle.Lib;
using SpaceBattle.Lib.Command;
using Xunit.Abstractions;

namespace SpaceBattle.Tests;

public sealed class SweptGridTests(ITestOutputHelper output) : ScopedTest
{
    private static readonly CollisionTable Table = CollisionTableTests.Prepare(new CollisionProfile(9, 4,
        new CollisionShape(1, 1, new Disc(0, 0, .25)),
        new CollisionShape(1, 1, new Disc(0, 0, 1)),
        new CollisionShape(1, 4, new Disc(0, 0, .25), new Disc(2, 0, .25))));

    private static Guid Id(int n) => new(n, 0, 0, new byte[8]);

    private static void RegisterCellSize(double size)
    {
        Func<object[], object> factory = _ => size;
        Ioc.Resolve<App.ICommand>("IoC.Register", "Battle.CellSize", factory).Execute();
    }

    private static CollisionPath Path(int i, bool dense) => i switch
    {
        0 => new(0, null, new(-2, -10), new(2, -10)),
        1 => new(0, null, new(2, -10), new(-2, -10)),
        2 => new(0, null, new(-2, -20), new(2, -20)),
        3 => new(0, null, new(0, -23), new(0, -19)),
        4 => new(1, null, new(1, 0), new(1, 0)),
        5 => new(1, null, new(3, 0), new(3, 0)),
        6 => new(2, new(1, 4), new(0, 10), new(0, 10)),
        7 => new(0, null, new(0, 12), new(0, 12)),
        _ => Stationary(dense ? 20 : 8 * i)
    };

    private static CollisionPath Stationary(int x) => new(1, null, new(x, 30), new(x, 30));

    private static void Add(int i, CollisionPath path)
    {
        var item = new Dictionary<string, object>
        {
            ["Type"] = i switch { 0 => "Projectile", 1 => "Ship", _ => "Rock" },
            ["Owner"] = i == 0 ? "A" : "B", ["Shape"] = path.Shape, ["Position"] = path.Start
        };
        if (path.Angle != null) item["Angle"] = path.Angle;
        Ioc.Resolve<ICommand>("Game.Registry.Add", Id(i), item).Execute();
        if (path.Start == path.End) return;
        item["Velocity"] = new Vector(path.End.Coordinates[0] - path.Start.Coordinates[0],
            path.End.Coordinates[1] - path.Start.Coordinates[1]);
        Ioc.Resolve<ICommand>("Actions.Start", item, "Move").Execute();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ThreeHundredObjectsMatchAllPairsInBothOrders(bool dense)
    {
        var paths = Enumerable.Range(0, 300).Select(i => Path(i, dense)).ToArray();
        var expected = new List<FrameContact>();
        for (int i = 0; i < paths.Length; i++)
        for (int j = i + 1; j < paths.Length; j++)
            if (Table.Query(paths[i], paths[j]) is { } hit)
            {
                // Object 299 appears in step 1 before the four queued movements.
                double start = j == 299 ? .2 : 0;
                int time = (int)Math.Round((start + (1 - start) * hit.Time) * 1e6, MidpointRounding.AwayFromZero);
                expected.Add(new(Id(i), Id(j), time, hit.Normal));
            }

        Assert.Contains(expected, p => p.First == Id(0) && p.Second == Id(1) && p.Time == 437500);
        Assert.DoesNotContain(expected, p => p.First == Id(2));
        Assert.Contains(expected, p => p.First == Id(4) && p.Second == Id(5));
        Assert.Contains(expected, p => p.First == Id(6) && p.Second == Id(7));
        var games = new LocalGames(Table.Register);
        foreach (var size in new[] { 2.0, 1.0, 4.0 })
        foreach (bool reverse in new[] { false, true })
        {
            var game = Guid.NewGuid();
            games.Create(game, () =>
            {
                RegisterCellSize(size);
                for (int i = 0; i < paths.Length - 1; i++)
                {
                    int n = reverse ? paths.Length - 2 - i : i;
                    Add(n, paths[n]);
                }
                Ioc.Resolve<Action<ICommand>>("Battle.BeforeRepeats")(new AppearOnce(paths[^1]));
            });
            var tick = games.Advance(game);
            var report = tick.Collisions!;
            Assert.Equal(expected.OrderBy(p => p.Time), report.Contacts);
            Assert.Equal(dense ? 291 : 0, report.Contacts.Count(c => c.Second == Id(299) && c.Time == 200_000));
            Assert.Equal(expected.Count + 1, report.CandidateCount);
            Assert.Equal(298, tick.Positions.Count);
            Assert.DoesNotContain(Id(0), tick.Positions.Keys);
            Assert.DoesNotContain(Id(1), tick.Positions.Keys);
            var next = games.Advance(game);
            Assert.DoesNotContain(next.Collisions!.Contacts, p => p.First == Id(0) || p.First == Id(1) || p.Second == Id(1));
            Assert.All(next.Collisions.Contacts.Where(p => p.Second == Id(299)), c => Assert.Equal(0, c.Time));
            output.WriteLine($"dense={dense} reverse={reverse} size={size} cells={report.OccupiedCells} pairs={report.CandidateCount} contacts={report.Contacts.Count}");
            games.Finish(game);
        }
    }

    private sealed class AppearOnce(CollisionPath path) : ICommand
    {
        public void Execute()
        {
            if (Ioc.Resolve<long>("Battle.Time") == 1) Add(299, path);
        }
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidCellSizeCannotStartSearch(double size)
    {
        var games = new LocalGames();
        games.Create(Id(0), () => RegisterCellSize(size));
        Assert.Throws<ArgumentOutOfRangeException>(() => games.Advance(Id(0)));
    }

    [Fact]
    public void HugeLegacySegmentsStillTestObjectsOnBothSidesOfInsertion()
    {
        var games = new LocalGames();
        games.Create(Id(0), () =>
        {
            foreach (var i in new[] { 1, 0, 2 })
            {
                var item = new Dictionary<string, object>
                {
                    ["Type"] = i == 0 ? "Projectile" : "Ship", ["Radius"] = .25,
                    ["Owner"] = i == 0 ? "A" : "B",
                    ["Position"] = new Vector(i == 0 ? -1_000_000 : i, 0),
                    ["Velocity"] = new Vector(2_000_000, 0)
                };
                Ioc.Resolve<ICommand>("Game.Registry.Add", Id(i), item).Execute();
                if (i == 0) Ioc.Resolve<ICommand>("Actions.Start", item, "Move").Execute();
            }
        });
        var result = games.Advance(Id(0));
        Assert.Equal(2, result.Collisions!.CandidateCount);
        Assert.Equal(Id(2), Assert.Single(result.Positions).Key);
    }
}
