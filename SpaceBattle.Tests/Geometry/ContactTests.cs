using SpaceBattle.Lib;

namespace SpaceBattle.Tests;

public class ContactTests
{
    private static readonly CollisionProfile Profile = CollisionProfile.First();
    private static CollisionPath Circle(int x, int y, int end) => new(1, null, new(x, y), new(end, y));

    [Fact]
    public void ReferenceHasNoTableSpeedLimit()
    {
        var a = Circle(-50, 0, 60);
        var b = Circle(40, 0, -70);
        Assert.Equal(new Contact(.4, (1, 0)), Profile.Reference(a, b));
        Assert.Equal(new Contact(.4, (-1, 0)), Profile.Reference(b, a));
        var origin = Circle(0, 0, 0);
        Assert.Equal(new Contact(.5, (0, -1)), Profile.Reference(Circle(-4, 2, 4), origin));
        Assert.Null(Profile.Reference(Circle(-4, 3, 4), origin));
        Assert.Null(Profile.Reference(Circle(3, 0, 3), origin));
        Assert.Null(Profile.Reference(Circle(4, 0, 3), origin));
        Assert.Equal(new Contact(0, null), Profile.Reference(origin, origin));
        Assert.Equal(new Contact(0, (1, 0)), Profile.Reference(origin, Circle(1, 0, 2)));
        Assert.Equal(new Contact(1, (1, 0)), Profile.Reference(origin, Circle(3, 0, 2)));
    }

    [Fact]
    public void EarliestComponentWinsBeforeQuantization()
    {
        var parts = new Disc[] { new(0, 0, .5), new(1 - Math.Sqrt(.75) + .0000001, .5, .5) };
        var profile = new CollisionProfile(2, 1, new CollisionShape(1, 1, parts),
            new CollisionShape(1, 1, new Disc(0, 0, .5)));
        parts[0] = new Disc(0, 0, 500);
        var a = new CollisionPath(0, null, new(0, 0), new(0, 0));
        var b = Circle(3, 0, 0);
        var hit = profile.Reference(a, b)!.Value;
        Assert.Equal((2 - .0000001) / 3, hit.Time, 12);
        Assert.Equal(-.5, hit.Normal!.Value.Y, 12);
    }
}
