using SpaceBattle.Lib;
using SpaceBattle.Lib.Command;

namespace SpaceBattle.Tests;

public sealed class PreparedBattleTests : ScopedTest
{
    private static CollisionTable Table(int grid) => CollisionTableTests.Prepare(new CollisionProfile(7, 2,
        new CollisionShape(1, 1, new Disc(0, 0, .25)),
        new CollisionShape(1, grid, new Disc(0, 0, .25), new Disc(1, 0, .25))));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void DuelChecksTargetDimensionBeforePublishingShot(int dimension)
    {
        var games = new LocalGames(Allow);
        var id = Guid.NewGuid();
        var target = Ship(8);
        target["Owner"] = "B";
        target["Radius"] = .25;
        if (dimension == 0) target.Remove("Position");
        else
        {
            target["Position"] = new Vector(new int[dimension]);
            ((Vector)target["Position"]).Coordinates[0] = 2;
        }
        games.Create(id, () =>
        {
            var ship = Ship(8);
            ship["Radius"] = .25;
            Add(_ship, ship);
            Add(_enemy, target);
        });
        var fire = new LocalOrder("A", "Fire", _ship);
        var result = games.Advance(id, fire);
        if (dimension != 2)
        {
            Assert.Single(result.Rejections);
            Assert.Equal(dimension == 0 ? 1 : 2, result.Positions.Count);
            target["Position"] = new Vector(2, 0);
            result = games.Advance(id, fire);
        }
        Assert.Equal(3, result.Positions.Count);
        Assert.Equal("A", games.Advance(id).Winner);
    }

    [Fact]
    public void StandaloneChecksUseTheSamePreparedPaths()
    {
        var table = Table(8);
        var first = Ship(8);
        var second = Ship(8);
        second["Position"] = new Vector(1, 0);
        var objects = new Dictionary<Guid, IDictionary<string, object>> { [_ship] = first, [_enemy] = second };
        Ioc.Resolve<App.ICommand>("IoC.Register", "Game.Registry", (object[] _) => objects).Execute();
        Ioc.Resolve<App.ICommand>("IoC.Register", "Collision.Snapshot", (object[] _) => new Dictionary<Guid, Vector>()).Execute();
        int removed = 0;
        Ioc.Resolve<App.ICommand>("IoC.Register", "Game.Registry.Delete", (object[] _) =>
        {
            removed++;
            return new EmptyCommand();
        }).Execute();
        new InitCollisionSystemCommand(table).Execute();
        var grid = Ioc.Resolve<SpatialGrid>("Collision.Grid");
        foreach (var (id, obj) in objects) grid.Add(id, (Vector)obj["Position"]);
        new CollisionCheckCommand(_ship, new(0, 0), new(0, 0), table).Execute();
        Assert.Equal(2, removed);
        Ioc.Resolve<ICommand>("Collision.CheckAll").Execute();
        Assert.Equal(4, removed);
    }

    [Fact]
    public void RejectUnsupportedBindingsAndTurnWithoutChangingCourse()
    {
        var games = new LocalGames(Allow);
        var id = Guid.NewGuid();
        var ship = Ship(8);
        games.Create(id, () =>
        {
            Table(8).Register();
            Assert.ThrowsAny<InvalidOperationException>(() => Add(_enemy, new Dictionary<string, object> { ["Shape"] = 0 }));
            void Invalid(Dictionary<string, object> obj)
            {
                obj["Position"] = new Vector(2, 0);
                Assert.ThrowsAny<InvalidOperationException>(() => Add(_enemy, obj));
            }
            Invalid(new());
            Invalid(new() { ["Radius"] = "bad" });
            Invalid(new() { ["Angle"] = "bad" });
            Invalid(new() { ["Radius"] = .5, ["Angle"] = new Angle(0, 8) });
            Invalid(new() { ["Radius"] = .5, ["Shape"] = 0, ["AngularVelocity"] = new Angle(1, 8) });
            Invalid(new() { ["Radius"] = 1.0, ["Angle"] = new Angle(0, 8) });
            Invalid(new() { ["Shape"] = 0, ["AngularVelocity"] = 2 });
            Add(_ship, ship);
        });
        ship["Angle"] = new Angle(7, 16);
        ship["AngularVelocity"] = new Angle(1, 16);
        var turn = new LocalOrder("A", "Rotate", _ship);
        Assert.Single(games.Advance(id, turn).Rejections);
        Assert.Equal(new Angle(7, 16), ship["Angle"]);
        ship["Angle"] = new Angle(7, 8);
        Assert.Single(games.Advance(id, turn).Rejections);
        Assert.Equal(new Angle(7, 8), ship["Angle"]);
    }

    [Fact]
    public void PreparedFireMissesAtLaunchAndHitsOnNextTick()
    {
        var games = new LocalGames(Allow);
        var id = Guid.NewGuid();
        games.Create(id, () =>
        {
            Table(8).Register();
            Add(_ship, Ship(8));
            var enemy = Ship(8);
            enemy["Owner"] = "B";
            enemy["Position"] = new Vector(2, 0);
            Add(_enemy, enemy);
        });
        Assert.Equal(3, games.Advance(id, new LocalOrder("A", "Fire", _ship)).Positions.Count);
        Assert.Equal("A", games.Advance(id).Winner);
    }

    private readonly Guid _ship = Guid.NewGuid(), _enemy = Guid.NewGuid();
    private static Dictionary<string, object> Ship(int grid) => new()
    {
        ["Type"] = "Ship", ["Owner"] = "A", ["Position"] = new Vector(0, 0),
        ["Shape"] = 1, ["Angle"] = new Angle(0, grid), ["AngularVelocity"] = new Angle(grid / 4, grid),
        ["Velocity"] = new Vector(3, 0)
    };

    private static void Add(Guid id, IDictionary<string, object> obj) =>
        Ioc.Resolve<ICommand>("Game.Registry.Add", id, obj).Execute();

    private static void Allow() => Ioc.Resolve<App.ICommand>("IoC.Register", "Authorization.GetPermissions",
        (object[] _) => new Dictionary<string, IEnumerable<string>> { ["*"] = ["*"] }).Execute();

    [Fact]
    public void TwoGamesUseIndependentGridsAndRejectUnpreparedObjects()
    {
        var games = new LocalGames(Allow);
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var ship = Ship(8);
        var other = Ship(16);
        var eight = Table(8);
        games.Create(a, () =>
        {
            eight.Register();
            var invalid = Ship(16);
            invalid["Angle"] = new Angle(2, 16);
            Assert.ThrowsAny<InvalidOperationException>(() => Add(_ship, invalid));
            Add(_ship, ship);
        });
        games.Create(b, () =>
        {
            Add(_ship, other);
            Table(16).Register();
            PropertyBindings.Getter<IRotatingObject, Angle>("AngularVelocity", _ => new Angle(1, 16));
        });
        var turn = new LocalOrder("A", "Rotate", _ship);
        games.Advance(a, turn);
        games.Advance(b, turn);
        Assert.Equal(new Angle(2, 8), ship["Angle"]);
        Assert.Equal(new Angle(1, 16), other["Angle"]);
        foreach (var (key, value) in new (string, object)[] { ("Position", new Vector(0)), ("Position", new Vector(0, 1, 2)),
            ("AngularVelocity", new Angle(2, 16)), ("Shape", 2), ("ShapeVersion", 2), ("Shape", "unsupported") })
        {
            var bad = Ship(8);
            bad[key] = value;
            Assert.ThrowsAny<InvalidOperationException>(() => games.Create(Guid.NewGuid(), () =>
            {
                Add(_enemy, bad);
                eight.Register();
            }));
        }
        Assert.Equal(2, games.Advance(a, turn).Number);
        Assert.Equal(new Angle(4, 8), ship["Angle"]);
        Assert.Equal(new Angle(1, 16), other["Angle"]);
    }

    [Fact]
    public void MoveAndRepeatRollbackBeforePublication()
    {
        var games = new LocalGames(Table(8).Register);
        var id = Guid.NewGuid();
        var ship = Ship(8);
        ship["Fuel"] = 10;
        games.Create(id, () => { Allow(); FuelMovement.Register(3); Add(_ship, ship); });
        var move = new LocalOrder("A", "Move", _ship);
        var result = games.Advance(id, move, new("A", "Start", _ship, "Move"));
        Assert.Single(result.Rejections);
        Assert.Equal(new Vector(0, 0), result.Positions[_ship]);
        Assert.Equal(new Vector(0, 0), games.Advance(id).Positions[_ship]);
        Assert.False(ship.ContainsKey("repeatableMove"));
        Assert.Equal(10, ship["Fuel"]);
        ship["Velocity"] = new Vector(-2, 2);
        Assert.Equal(new Vector(-2, 2), games.Advance(id, move).Positions[_ship]);
        Assert.Equal(7, ship["Fuel"]);
    }

    [Fact]
    public void DuelUsesOrientationAfterTurnForContact()
    {
        var id = Guid.NewGuid();
        var games = new LocalGames(Allow);
        games.Create(id, () =>
        {
            Table(8).Register();
            Add(_ship, Ship(8));
            var enemy = Ship(8);
            enemy["Owner"] = "B";
            enemy["Position"] = new Vector(10, 0);
            Add(_enemy, enemy);
            Add(Guid.NewGuid(), new Dictionary<string, object>
            {
                ["Type"] = "Projectile", ["Owner"] = "B", ["Radius"] = .25, ["Position"] = new Vector(0, 1)
            });
        });
        var result = games.Advance(id, new LocalOrder("A", "Rotate", _ship));
        Assert.Equal("B", result.Winner);
        Assert.Single(result.Positions);
    }
}
