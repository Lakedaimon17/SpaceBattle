using SpaceBattle.Lib;

namespace SpaceBattle.Tests;

public class CodeGenerationTests : ScopedTest
{
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _id = Guid.NewGuid();
    private const string Player = "pilot";
    private const string VelocityKey = "Properties.SpaceBattle.Lib.IMovingObject.Velocity";

    private static Dictionary<string, object> Ship() => new()
    {
        ["Type"] = "Ship",
        ["Owner"] = Player,
        ["Position"] = new Vector(2, 3),
        ["Velocity"] = new Vector(1, -2),
        ["Angle"] = new Angle(0, 8),
        ["AngularVelocity"] = new Angle(2, 8)
    };

    private void Seed(IDictionary<string, object> target)
    {
        Ioc.Resolve<ICommand>("Game.Registry.Add", _id, target).Execute();
        Register("Authorization.GetPermissions", _ =>
            new Dictionary<string, IEnumerable<string>> { [_id.ToString()] = ["*"] });
    }

    private static void Register(string key, Func<object[], object> factory) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", key, factory).Execute();

    [Fact]
    public void OneGameCanReplaceJustTheVelocityGetter()
    {
        var games = new LocalGames();
        var a = Ship();
        var b = Ship();
        games.Create(_a, () => Seed(a));
        games.Create(_b, () =>
        {
            Seed(b);
            Register(VelocityKey, args =>
            {
                Assert.Same(b, args[0]);
                return new Vector(3, 0);
            });
        });

        games.Execute(_a, Player, "Move", _id);
        games.Execute(_b, Player, "Move", _id);
        Assert.Equal(new Vector(3, 1), a["Position"]);
        Assert.Equal(new Vector(5, 3), b["Position"]);
    }

    private static Func<object[], object> MoveFactory() =>
        Ioc.Resolve<CommandGenerator>("CodeGeneration")
            .PrepareCommand(typeof(MoveCommand), typeof(IMovingObject), "Adapters.IMovingObject");

    private static Dictionary<string, object> PoweredShip()
    {
        var ship = Ship();
        ship.Remove("Velocity");
        ship["Speed"] = 3;
        return ship;
    }

    [Fact]
    public void SameFactoryUsesStoredOrComputedVelocityAndReadsTheNewCourse()
    {
        var games = new LocalGames();
        var a = Ship();
        var b = PoweredShip();
        Func<object[], object>? factory = null;
        games.Create(_a, () =>
        {
            Seed(a);
            factory = MoveFactory();
        });
        games.Create(_b, () =>
        {
            Seed(b);
            ComputedVelocity.Register();
            Assert.Same(factory, MoveFactory());
            Assert.NotSame(factory!([b]), factory([b]));
        });
        _ = new LocalGames(() => Assert.NotSame(factory, MoveFactory()));

        games.Execute(_a, Player, "Move", _id);
        Assert.Equal(new Vector(3, 1), a["Position"]);
        games.Execute(_b, Player, "Move", _id);
        Assert.Equal(new Vector(5, 3), b["Position"]);
        games.Execute(_b, Player, "Rotate", _id);
        Assert.Equal(new Angle(2, 8), b["Angle"]);
        games.Execute(_b, Player, "Move", _id);
        Assert.Equal(new Vector(5, 6), b["Position"]);
        games.Execute(_a, Player, "Move", _id);
        Assert.Equal(new Vector(4, -1), a["Position"]);
        Assert.False(b.ContainsKey("Velocity"));
    }

    [Theory]
    [InlineData("Speed")]
    [InlineData("Angle")]
    public void BadShipDoesNotFallBackToStoredVelocityOrChangeTheCallersScope(string missing)
    {
        var games = new LocalGames();
        var a = Ship();
        var b = Ship();
        b["Speed"] = 3;
        b.Remove(missing);
        games.Create(_a, () => Seed(a));
        games.Create(_b, () =>
        {
            Seed(b);
            ComputedVelocity.Register();
        });
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        var error = Assert.Throws<ArgumentException>(() => games.Execute(_b, Player, "Move", _id));
        Assert.Equal(missing, error.ParamName);
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
        Assert.Equal(new Vector(2, 3), b["Position"]);
        games.Execute(_a, Player, "Move", _id);
        Assert.Equal(new Vector(3, 1), a["Position"]);
    }

    [Fact]
    public void RepeatedMacroReadsTheNewCourseAndProjectileKeepsItsOwnVector()
    {
        var games = new LocalGames();
        var b = PoweredShip();
        b["Fuel"] = 4;
        games.Create(_b, () =>
        {
            Seed(b);
            ComputedVelocity.Register();
            FuelMovement.Register(2);
        });
        var start = games.Advance(_b, new LocalOrder(Player, "Start", _id, "Move"),
            new LocalOrder(Player, "Fire", _id));
        Assert.Empty(start.Rejections);
        var projectile = Assert.Single(start.Positions.Keys, key => key != _id);
        var first = games.Advance(_b);
        Assert.Equal(new Vector(5, 3), first.Positions[_id]);
        Assert.Equal(new Vector(4, 3), first.Positions[projectile]);
        Assert.Equal(2, b["Fuel"]);
        var second = games.Advance(_b, new LocalOrder(Player, "Rotate", _id));
        Assert.Equal(new Vector(5, 6), second.Positions[_id]);
        Assert.Equal(new Vector(6, 3), second.Positions[projectile]);
        Assert.Equal(0, b["Fuel"]);
        Assert.False(b.ContainsKey("Velocity"));
    }

    [Fact]
    public void ComputedModuleRoundsDiagonalComponentsAndPreservesUntypedObjects()
    {
        var games = new LocalGames();
        var ship = PoweredShip();
        ship["Angle"] = new Angle(3, 8);
        games.Create(_b, () =>
        {
            Seed(ship);
            ComputedVelocity.Register();
            var plain = Ship();
            plain.Remove("Type");
            Assert.Equal(plain["Velocity"], Ioc.Resolve<IMovingObject>("Adapters.IMovingObject", plain).Velocity);
        });
        games.Execute(_b, Player, "Move", _id);
        Assert.Equal(new Vector(0, 5), ship["Position"]);
    }

    [Theory]
    [InlineData("Angle")]
    [InlineData("Position")]
    public void RepeatedFireOnlyNeedsPoseFromGeneratedAdapters(string field)
    {
        var games = new LocalGames();
        var ship = Ship();
        ship.Remove("AngularVelocity");
        ship.Remove("Velocity");
        ship["Radius"] = .25;
        ship["Alternate"] = ship[field];
        ship.Remove(field);
        games.Create(_b, () =>
        {
            Seed(ship);
            if (field == "Angle")
                PropertyBindings.Getter<IRotatingObject, Angle>("Angle", item => (Angle)item["Alternate"]);
            else
            {
                Vector Read(IDictionary<string, object> item) =>
                    (Vector)(item.TryGetValue("Position", out var value) ? value : item["Alternate"]);
                PropertyBindings.Getter<IMovingObject, Vector>("Position", Read);
                Register("Battle.Position.Read", args => Read((IDictionary<string, object>)args[0]));
            }
        });
        games.Execute(_b, Player, "Fire", _id);
        var started = games.Advance(_b, new LocalOrder(Player, "Start", _id, "Fire"));
        Assert.Empty(started.Rejections);
        Assert.Equal(2, started.Positions.Count);
        var repeated = games.Advance(_b);
        Assert.Equal(3, repeated.Positions.Count);
        Assert.Contains(new Vector(2, 3), repeated.Positions.Where(p => p.Key != _id).Select(p => p.Value));
    }

    public static class Plugin
    {
        public interface IFuelBurnable { int Charge { get; set; } }
        public sealed class Refuel(IFuelBurnable target) : ICommand
        {
            public void Execute() => target.Charge++;
        }

        public interface IMovingObject { int Charge { get; set; } }
        public sealed class Recharge(IMovingObject target) : ICommand
        {
            public void Execute() => target.Charge++;
        }
    }

    [Fact]
    public void NewModuleCannotShadowHandwrittenFuelAdapter()
    {
        var games = new LocalGames();
        var error = Assert.Throws<ArgumentException>(() => games.Create(_b, () =>
        {
            FuelMovement.Register(2);
            Ioc.Resolve<CommandGenerator>("CodeGeneration")
                .Register("Commands.Refuel", typeof(Plugin.Refuel), typeof(Plugin.IFuelBurnable));
        }));
        Assert.Contains("Adapters.IFuelBurnable", error.Message);
        Assert.Contains(typeof(IFuelBurnable).FullName!, error.Message);
        Assert.Contains(typeof(Plugin.IFuelBurnable).FullName!, error.Message);
        Assert.Throws<KeyNotFoundException>(() => games.State(_b));
    }

    [Fact]
    public void ConflictingInheritedAdapterIsRejectedBeforeGamePublication()
    {
        var games = new LocalGames();
        var a = Ship();
        var b = Ship();
        b["Charge"] = 1;
        games.Create(_a, () => Seed(a));
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        var error = Assert.Throws<ArgumentException>(() => games.Create(_b, () =>
        {
            Seed(b);
            Ioc.Resolve<CommandGenerator>("CodeGeneration")
                .Register("Commands.Recharge", typeof(Plugin.Recharge), typeof(Plugin.IMovingObject));
        }));
        Assert.Contains("Adapters.IMovingObject", error.Message);
        Assert.Contains(typeof(IMovingObject).FullName!, error.Message);
        Assert.Contains(typeof(Plugin.IMovingObject).FullName!, error.Message);
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
        Assert.Throws<KeyNotFoundException>(() => games.State(_b));
        games.Execute(_a, Player, "Move", _id);
        Assert.Equal(new Vector(3, 1), a["Position"]);
        games.Create(_b, () =>
        {
            Seed(b);
            Ioc.Resolve<CommandGenerator>("CodeGeneration")
                .Register("Commands.Move", typeof(MoveCommand), typeof(IMovingObject));
        });
        games.Execute(_b, Player, "Move", _id);
        Assert.Equal(new Vector(3, 1), b["Position"]);
    }

    [Fact]
    public void DefaultShipRecomputesVelocityOnEveryReadAndRepeat()
    {
        var games = new LocalGames();
        var ship = PoweredShip();
        games.Create(_b, () =>
        {
            Seed(ship);
            var view = Ioc.Resolve<IMovingObject>("Adapters.IMovingObject", ship);
            var first = view.Velocity;
            Assert.Equal(new Vector(3, 0), first);
            Assert.NotSame(first, view.Velocity);
            ship["Speed"] = 5;
            Assert.Equal(new Vector(5, 0), view.Velocity);
        });
        Assert.Empty(games.Advance(_b, new LocalOrder(Player, "Start", _id, "Move")).Rejections);
        Assert.Equal(new Vector(7, 3), games.Advance(_b).Positions[_id]);
        ship["Speed"] = 2;
        var rotated = games.Advance(_b, new LocalOrder(Player, "Rotate", _id));
        Assert.Equal(new Vector(7, 5), rotated.Positions[_id]);
        Assert.False(ship.ContainsKey("Velocity"));
        ship["Velocity"] = new Vector(99, 99);
        Assert.Equal(new Vector(7, 7), games.Advance(_b).Positions[_id]);
    }

    [Theory]
    [InlineData(1, 12, 3, 2)]
    [InlineData(2, 12, 2, 3)]
    [InlineData(4, 12, -2, 3)]
    [InlineData(7, 12, -3, -2)]
    [InlineData(8, 12, -2, -3)]
    [InlineData(10, 12, 2, -3)]
    [InlineData(11, 12, 3, -2)]
    [InlineData(10, 24, -3, 2)]
    public void ExactHalfComponentsRoundAwayFromZero(int n, int grid, int x, int y)
    {
        var games = new LocalGames();
        var ship = PoweredShip();
        ship["Position"] = new Vector(0, 0);
        ship["Angle"] = new Angle(n, grid);
        games.Create(_a, () =>
        {
            Seed(ship);
            ComputedVelocity.Register();
        });
        games.Execute(_a, Player, "Move", _id);
        Assert.Equal(new Vector(x, y), ship["Position"]);
    }

    public interface ICharge
    {
        int Charge { get; set; }
        bool Ready { set; }
    }

    public sealed class ChargeCommand(ICharge item) : ICommand
    {
        public void Execute()
        {
            item.Charge += 2;
            item.Ready = true;
        }
    }

    private static void RegisterCharge() =>
        Ioc.Resolve<CommandGenerator>("CodeGeneration").Register("Commands.Charge", typeof(ChargeCommand), typeof(ICharge));

    [Fact]
    public void NewAbilityUsesTheSameOrderPathOnlyWhereItsModuleWasRegistered()
    {
        var games = new LocalGames();
        var a = Ship();
        var b = Ship();
        a["Charge"] = b["Charge"] = 1;
        games.Create(_a, () => Seed(a));
        games.Create(_b, () =>
        {
            Seed(b);
            RegisterCharge();
        });
        var order = new LocalOrder(Player, "Charge", _id);
        Assert.Single(games.Advance(_a, order).Rejections);
        Assert.Empty(games.Advance(_b, order).Rejections);
        Assert.Equal(1, a["Charge"]);
        Assert.False(a.ContainsKey("Ready"));
        Assert.Equal(3, b["Charge"]);
        Assert.Equal(true, b["Ready"]);
    }

    private sealed class Run(Action run) : ICommand
    {
        public void Execute() => run();
    }

    [Fact]
    public void FailedMacroRestoresExistingAndNewFieldsBeforeHandlingTheError()
    {
        var games = new LocalGames();
        var ship = Ship();
        ship["Charge"] = 7;
        bool handled = false;
        games.Create(_b, () =>
        {
            Seed(ship);
            RegisterCharge();
            Register("Commands.Test", args => Ioc.Resolve<ICommand>("Commands.Macro",
                Ioc.Resolve<ICommand>("Commands.Charge", args),
                new Run(() =>
                {
                    Assert.Equal(9, ship["Charge"]);
                    Assert.Equal(true, ship["Ready"]);
                    throw new IOException();
                })));
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.IsType<IOException>(args[0]);
                Assert.Equal(7, ship["Charge"]);
                Assert.False(ship.ContainsKey("Ready"));
                handled = true;
            }));
        });
        var result = games.Advance(_b, new LocalOrder(Player, "Test", _id));
        Assert.IsType<IOException>(Assert.Single(result.Rejections));
        Assert.True(handled);
    }

    [Fact]
    public void SetterOverrideExecutesInBAndCanUndoAWriteThatThrows()
    {
        var games = new LocalGames(RegisterCharge);
        var a = Ship();
        var b = Ship();
        a["Charge"] = b["Charge"] = 4;
        int writes = 0;
        games.Create(_a, () => Seed(a));
        games.Create(_b, () =>
        {
            Seed(b);
            PropertyBindings.Setter<ICharge, int>("Charge", (item, value) => new Run(() =>
            {
                Assert.Same(b, item);
                var previous = item["Charge"];
                Ioc.Resolve<Action<Action>>("Game.Action.RecordUndo")(() => item["Charge"] = previous);
                item["Charge"] = value * 2;
                if (++writes == 2) throw new IOException();
            }));
        });
        games.Execute(_a, Player, "Charge", _id);
        games.Execute(_b, Player, "Charge", _id);
        Assert.Equal(6, a["Charge"]);
        Assert.Equal(12, b["Charge"]);
        Assert.Throws<IOException>(() => games.Execute(_b, Player, "Charge", _id));
        Assert.Equal(12, b["Charge"]);
    }

    [Theory]
    [InlineData("interface", "IEnumerable")]
    [InlineData("property", "Power")]
    [InlineData("getter", "Ready")]
    [InlineData("setter", "Velocity.Set")]
    [InlineData("type", "Charge")]
    [InlineData("strategy", "Velocity")]
    [InlineData("conflict", "Commands.Charge")]
    public void InvalidModuleIsNotPublishedAndDoesNotAffectOtherGames(string problem, string detail)
    {
        var games = new LocalGames();
        var a = Ship();
        var b = Ship();
        games.Create(_a, () => Seed(a));
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        var error = Assert.ThrowsAny<ArgumentException>(() => games.Create(_b, () =>
        {
            Seed(b);
            switch (problem)
            {
                case "interface":
                    Ioc.Resolve<CommandGenerator>("CodeGeneration")
                        .Register("Commands.Broken", typeof(ChargeCommand), typeof(IEnumerable<int>));
                    break;
                case "property": PropertyBindings.Getter<ICharge, int>("Power", _ => 1); break;
                case "getter": PropertyBindings.Getter<ICharge, bool>("Ready", _ => true); break;
                case "setter": PropertyBindings.Setter<IMovingObject, Vector>("Velocity", (_, _) => new Run(() => { })); break;
                case "type": PropertyBindings.Getter<ICharge, string>("Charge", _ => "invalid"); break;
                case "strategy": PropertyBindings.Getter<IMovingObject, Vector>("Velocity", null!); break;
                case "conflict":
                    Register("Commands.Charge", _ => new Run(() => { }));
                    RegisterCharge();
                    break;
            }
        }));
        Assert.Contains(detail, error.Message);
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
        Assert.Throws<KeyNotFoundException>(() => games.State(_b));
        games.Execute(_a, Player, "Move", _id);
        Assert.Equal(new Vector(3, 1), a["Position"]);
        games.Create(_b, () => Seed(b));
        Assert.Single(games.Advance(_b, new LocalOrder(Player, "Charge", _id)).Rejections);
    }

    [Fact]
    public void StartResolvesAManualAdapterOnceWithoutReadingItBeforeTheStep()
    {
        var games = new LocalGames();
        var ship = Ship();
        int calls = 0;
        var adapter = new Moq.Mock<IMovingObject>();
        games.Create(_b, () =>
        {
            Seed(ship);
            Register("Adapters.IMovingObject", _ =>
            {
                calls++;
                return adapter.Object;
            });
        });
        Assert.Empty(games.Advance(_b, new LocalOrder(Player, "Start", _id, "Move")).Rejections);
        Assert.Equal(1, calls);
        adapter.VerifyNoOtherCalls();
    }

    [Fact]
    public void StartValidatesTheActualMoveInsideAMacroBeforeEnqueue()
    {
        var games = new LocalGames();
        var ship = PoweredShip();
        ship.Remove("Speed");
        ship["Fuel"] = 4;
        games.Create(_b, () =>
        {
            Seed(ship);
            FuelMovement.Register(2);
        });
        var result = games.Advance(_b, new LocalOrder(Player, "Start", _id, "Move"));
        Assert.Equal("Velocity", Assert.IsType<ArgumentException>(Assert.Single(result.Rejections)).ParamName);
        Assert.False(ship.ContainsKey("repeatableMove"));
        Assert.Equal(4, ship["Fuel"]);
        ship["Velocity"] = new Vector(2, 0);
        games.Execute(_b, Player, "Move", _id);
        Assert.Equal(new Vector(4, 3), ship["Position"]);
    }
}
