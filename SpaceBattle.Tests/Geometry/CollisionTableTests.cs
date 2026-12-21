using System.Diagnostics;
using SpaceBattle.Lib;
using Xunit.Abstractions;

namespace SpaceBattle.Tests;

public class CollisionTableTests(ITestOutputHelper output) : ScopedTest
{
    internal static CollisionTable Prepare(CollisionProfile profile)
    {
        using var data = new MemoryStream();
        CollisionTable.Generate(data, profile);
        data.Position = 0;
        return CollisionTable.Load(data, profile);
    }

    private static CollisionPath Path(int x, int y, int vx, int vy, int shape = 0, Angle? course = null) =>
        new(shape, course, new(x, y), new(x + vx, y + vy));

    [Fact]
    public void FirstProfileFitsBudgetAndFindsSimultaneousCrossings()
    {
        var catalogStart = GC.GetAllocatedBytesForCurrentThread();
        var profile = CollisionProfile.First();
        var catalogBytes = GC.GetAllocatedBytesForCurrentThread() - catalogStart;
        Assert.Equal(10, profile.VariantCount);
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, "first.sbc");
        var timer = Stopwatch.StartNew();
        using (var file = File.Create(path)) CollisionTable.Generate(file, profile);
        var generation = timer.Elapsed;
        using var input = File.OpenRead(path);
        timer.Restart();
        var before = GC.GetAllocatedBytesForCurrentThread();
        var index = CollisionTable.Load(input, profile);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        var loading = timer.Elapsed;
        Assert.InRange(allocated + catalogBytes, index.StateCount * 9L, CollisionTable.MemoryLimit);
        Assert.Equal(5_899_357, index.StateCount);
        Assert.Equal(1_288 + index.StateCount * 9L + 32, input.Length);
        var a = Path(-2, 0, 4, 0);
        var b = Path(0, -2, 0, 4);
        Assert.Null(index.Query(a, Path(0, -3, 0, 4)));
        Check(profile, index, a, b);
        Assert.Equal(.411612, index.Query(a, b)!.Value.Time);
        Assert.Equal(new Contact(0, null), index.Query(a, a));
        var left = Path(-5, 0, 4, 0, 1);
        var right = Path(5, 0, -4, 0, 1);
        Assert.Equal(new Contact(1, (1, 0)), index.Query(left, right));
        Assert.Equal(new Contact(1, (-1, 0)), index.Query(right, left));
        Assert.Null(index.Query(left, Path(6, 0, -4, 0, 1)));
        Assert.Null(index.Query(Path(int.MinValue, 0, 0, 0), Path(int.MaxValue, 0, 0, 0)));
        Assert.Null(index.Query(a, Path(0, -50, 0, 0)));
        Assert.Null(index.Query(a, Path(0, 50, 0, 0)));
        var compound = Path(0, 0, 0, 0, 2, new(2, 8));
        Assert.NotNull(index.Query(compound, Path(0, 1, 0, 0)));
        Assert.Null(index.Query(compound, Path(-1, 0, 0, 0)));
        output.WriteLine($"states={index.StateCount} file={input.Length} catalog={catalogBytes} allocated={allocated} generation={generation} load={loading}");
        var measurements = new CollisionMeasurements(index, output);
        measurements.Pair("circles", a, b);
        measurements.Pair("compound", compound, Path(0, 1, 0, 0));
        measurements.Scene(dense: false);
        measurements.Scene(dense: true);
        ShareIndexBetweenGames(index);
        CompareWholeFirstProfile(index);
    }

    private static void ShareIndexBetweenGames(CollisionTable table)
    {
        var games = new LocalGames(table.Register);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var id = Guid.NewGuid();
        void Configure()
        {
            Assert.Same(table, Ioc.Resolve<CollisionTable>("Battle.Geometry"));
            var unsupported = new Dictionary<string, object> { ["Radius"] = .5, ["Position"] = new Vector(2, 0) };
            Assert.ThrowsAny<InvalidOperationException>(() =>
                Ioc.Resolve<ICommand>("Game.Registry.Add", id, unsupported).Execute());
            var ship = new Dictionary<string, object>
            {
                ["Type"] = "Ship", ["Owner"] = "A", ["Radius"] = .25, ["Position"] = new Vector(2, 0)
            };
            Ioc.Resolve<ICommand>("Game.Registry.Add", id, ship).Execute();
        }
        games.Create(a, Configure);
        games.Create(b, () =>
        {
            Configure();
            Meteorites.Register(1, 1, 1, new(-4, 0), new(1, 0), _ => false, radius: 1);
        });
        Assert.Equal(2, games.Advance(b).Positions.Count);
        Assert.Single(games.Advance(a).Positions);
        Assert.Contains(new Vector(-3, 0), games.Advance(b).Positions.Values);
        Assert.Equal(1, games.State(a).Number);
    }

    private static void CompareWholeFirstProfile(CollisionTable table)
    {
        // Independently enumerate the conservative envelope, including culling outside tight blocks.
        var poses = new[] { Path(0, 0, 0, 0), Path(0, 0, 0, 0, 1) }
            .Concat(Enumerable.Range(0, 8).Select(k => Path(0, 0, 0, 0, 2, new(k, 8)))).ToArray();
        var points = new Vector[29, 29];
        for (int x = 0; x < 29; x++)
        for (int y = 0; y < 29; y++)
            points[x, y] = new Vector(x - 14, y - 14);
        for (int i = 0; i < poses.Length; i++)
        for (int j = i; j < poses.Length; j++)
        for (int x = 4; x <= 24; x++)
        for (int y = 4; y <= 24; y++)
        for (int vx = -8; vx <= 8; vx++)
        for (int vy = -8; vy <= 8; vy++)
        {
            var a = poses[i] with { End = points[14 - vx / 2, 14 - vy / 2] };
            var b = poses[j] with { Start = points[x, y], End = points[x + vx - vx / 2, y + vy - vy / 2] };
            var reference = table.Profile.Reference(a, b);
            var result = table.Query(a, b);
            if (reference.HasValue != result.HasValue ||
                reference is { } hit && (Math.Abs(hit.Time - result!.Value.Time) > .500001e-6 ||
                hit.Normal.HasValue != result.Value.Normal.HasValue ||
                hit.Normal is { } n && (Math.Abs(n.X - result.Value.Normal!.Value.X) > .500001 / 32767 ||
                                         Math.Abs(n.Y - result.Value.Normal.Value.Y) > .500001 / 32767)))
                Assert.Fail($"Variants {i},{j}, d=({x - 14},{y - 14}), delta=({vx},{vy}): {reference} vs {result}");
        }
    }

    private static void Check(CollisionProfile profile, CollisionTable table, CollisionPath a, CollisionPath b)
    {
        var expected = profile.Reference(a, b);
        var result = table.Query(a, b);
        Assert.Equal(expected.HasValue, result.HasValue);
        if (expected is not { } hit) return;
        Assert.Equal(Math.Round(hit.Time * 1e6, MidpointRounding.AwayFromZero) / 1e6, result!.Value.Time);
        Assert.Equal(hit.Normal.HasValue, result.Value.Normal.HasValue);
        if (hit.Normal is not { } n) return;
        Assert.InRange(Math.Abs(result.Value.Normal!.Value.X - n.X), 0, .500001 / 32767);
        Assert.InRange(Math.Abs(result.Value.Normal.Value.Y - n.Y), 0, .500001 / 32767);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AllSmallProfileStatesMatchReference(bool composite)
    {
        Disc[] parts = composite ? [new(0, 0, .5), new(1, 0, .25), new(0, -.5, .25), new(-1, 0, .5)] : [new(0, 0, 1)];
        var profile = new CollisionProfile(2, 1, new CollisionShape(1, 1, parts));
        var table = Prepare(profile);
        Assert.Equal(composite ? 9 * 7 * 25 : 9 * 9 * 25, table.StateCount);
        for (int x = -6; x <= 6; x++)
        for (int y = -5; y <= 5; y++)
        for (int vx = -2; vx <= 2; vx++)
        for (int vy = -2; vy <= 2; vy++)
        {
            var a = Path(0, 0, -vx / 2, -vy / 2);
            var b = Path(x, y, vx - vx / 2, vy - vy / 2);
            Check(profile, table, a, b);
        }
    }
}
