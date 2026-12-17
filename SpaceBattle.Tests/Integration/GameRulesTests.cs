using SpaceBattle.Lib;
using SpaceBattle.Lib.Interfaces;

namespace SpaceBattle.Tests;

public sealed class GameRulesTests : ScopedTest
{
    private sealed class Run(Action action) : ICommand
    {
        public void Execute() => action();
    }

    private sealed class Receiver(Action<ICommand> receive) : ICommandReceiver
    {
        public void Receive(ICommand command) => receive(command);
    }

    private readonly LocalGames _games = new();
    private readonly Guid _a = Guid.NewGuid(), _b = Guid.NewGuid();
    private readonly Guid _id = Guid.NewGuid(), _other = Guid.NewGuid();
    private readonly Dictionary<string, IEnumerable<string>> _rights = new() { ["*"] = ["*"] };
    private const string Pilot = "pilot";
    private static Dictionary<string, object> Ship(int x = 0, int fuel = 4) => new()
    {
        ["Type"] = "Ship", ["Owner"] = Pilot, ["Radius"] = .25,
        ["Position"] = new Vector(x, 0), ["Velocity"] = new Vector(1, 0),
        ["Angle"] = new Angle(0, 8), ["AngularVelocity"] = new Angle(1, 8),
        ["Fuel"] = fuel
    };

    private static void Register(string key, Func<object[], object> factory) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", key, factory).Execute();

    private static void Add(Guid id, object item) => Ioc.Resolve<ICommand>("Game.Registry.Add", id, item).Execute();
    private static Dictionary<Guid, IDictionary<string, object>> Registry() =>
        Ioc.Resolve<Dictionary<Guid, IDictionary<string, object>>>("Game.Registry");

    private void Create(Guid game, object ship, Action configure) => _games.Create(game, () =>
    {
        Register("Authorization.GetPermissions", _ => _rights);
        Add(_id, ship);
        configure();
    });

    private LocalOrder Order(string action, params object[] args) => new(Pilot, action, _id, args);
    private TickResult Tick(params LocalOrder[] orders) => _games.Advance(_b, orders);

    private LocalOrder Transfer(int amount = 2) => Order("Refuel", _other, amount);

    private static void Meteors() =>
        Meteorites.Register(2, 3, 2, new Vector(-4, 4), new Vector(1, 0), p => p.Coordinates[0] > 4);

    private static ActionEffect DoubleTurn(int? duration = 3) =>
        new("Double", "Rotate", duration, (_, inner) => new Run(() =>
        {
            inner.Execute();
            inner.Execute();
        }));

    [Fact]
    public void FullBattleEndsOnMeteorContactAfterTheGhostExpiresOnlyInB()
    {
        var table = CollisionTableTests.Prepare(CollisionProfile.First());
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        var front = Guid.NewGuid();
        var rear = Guid.NewGuid();
        var a = Ship();
        var b = Ship();
        b.Remove("Velocity");
        b["Speed"] = 1;
        b["Ammo"] = 1;
        var recipient = Ship(2, 3);

        void Fleet(Dictionary<string, object> tanker)
        {
            table.Register();
            Add(_other, tanker);
            var first = Ship(3);
            var last = Ship();
            first["Owner"] = last["Owner"] = "opponent";
            last["Position"] = new Vector(-2, 4);
            Add(front, first);
            Add(rear, last);
        }

        Create(_a, a, () => Fleet(Ship(2, 3)));
        Create(_b, b, () =>
        {
            Fleet(recipient);
            FuelMovement.Register(2);
            Refueling.Register(2, 6, 2);
            Ammunition.Register();
            ComputedVelocity.Register();
            ActionEffects.Register(DoubleTurn());
            Meteorites.Register(2, 3, 2, new(-4, 4), new(1, 0), p => p.Coordinates[0] > 4, radius: 1);
            ContactReactions.Ghost("Pass", duration: 2);
        });

        LocalOrder[] opening = [Order("Move"), Transfer(), Order("Fire"),
            Order("ActivateEffect", "Double"), Order("Rotate")];
        var first = Tick(opening);
        Assert.All(first.Orders, order => Assert.Equal(OrderStatus.Executed, order.Status));
        Assert.Equal(new Vector(1, 0), first.Positions[_id]);
        Assert.Equal(0, b["Fuel"]);
        Assert.Equal(5, recipient["Fuel"]);
        Assert.Equal(0, b["Ammo"]);
        Assert.Equal(new Angle(2, 8), b["Angle"]);
        Assert.False(b.ContainsKey("Velocity"));
        var shot = Assert.Single(first.Positions.Keys, id => id != _id && id != _other && id != front && id != rear);
        Assert.Equal(first.Positions[_id], first.Positions[shot]);

        var control = _games.Advance(_a, opening);
        Assert.Equal(new[] { "Refuel", "ActivateEffect" },
            control.Orders.Where(o => o.Status == OrderStatus.Rejected).Select(o => o.Action));
        Assert.Equal(new Angle(1, 8), a["Angle"]);
        Assert.Equal(4, a["Fuel"]);

        var second = Tick(Order("Fire"), new LocalOrder("opponent", "ActivateEffect", rear, "Pass"));
        Assert.Equal(OrderStatus.Rejected, second.Orders[0].Status);
        Assert.Equal(OrderStatus.Executed, second.Orders[1].Status);
        Assert.DoesNotContain(shot, second.Positions.Keys);
        Assert.DoesNotContain(front, second.Positions.Keys);
        Assert.Equal(4, second.Positions.Count);
        var meteor = Assert.Single(second.Positions, p => p.Value == new Vector(-4, 4)).Key;
        Assert.Equal(3, _games.Advance(_a).Positions.Count);

        bool IsImpact(FrameContact c) => (c.First == meteor && c.Second == rear) ||
            (c.Second == meteor && c.First == rear);
        var third = Tick();
        Assert.Equal(750_000, Assert.Single(third.Collisions!.Contacts, IsImpact).Time);
        Assert.Equal(new Vector(-3, 4), third.Positions[meteor]);
        Assert.Contains(rear, third.Positions.Keys);
        Assert.False(third.Outcome.IsFinished);
        var last = Tick();
        Assert.Equal(0, Assert.Single(last.Collisions!.Contacts, IsImpact).Time);
        Assert.Equal(Pilot, last.Winner);
        Assert.Equal(new[] { _id, _other }.Order(), last.Positions.Keys.Order());
        Assert.Throws<KeyNotFoundException>(() => _games.State(_b));
        Assert.Equal(2, _games.State(_a).Number);
        Assert.Contains(rear, _games.Advance(_a).Positions.Keys);
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
    }

    private sealed class ReserveReached : Exception;

    private static class EmergencyReserve
    {
        public static void Install(int cost, int minimum)
        {
            Register("Reserve.Check", args => new Run(() =>
            {
                var tank = Ioc.Resolve<IFuelCheckable>("Adapters.IFuelCheckable", args[0]);
                if ((long)tank.Fuel - cost < minimum) throw new ReserveReached();
            }));
            FuelMovement.Register(cost, "Reserve.Check");
        }
    }

    [Fact]
    public void IndependentReserveCheckGuardsBothOrdersAndQueuedStepsOnlyInB()
    {
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        var a = Ship();
        var b = Ship();
        int handled = 0;
        Create(_a, a, () => FuelMovement.Register(2));
        Create(_b, b, () =>
        {
            EmergencyReserve.Install(2, 2);
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.IsType<ReserveReached>(args[0]);
                handled++;
            }));
        });
        foreach (var game in new[] { _a, _b })
        {
            Assert.Empty(_games.Advance(game, Order("Start", "Move")).Rejections);
            Assert.Equal(new Vector(1, 0), _games.Advance(game).Positions[_id]);
        }
        Assert.Equal(new Vector(1, 0), Tick().Positions[_id]);
        Assert.False(b.ContainsKey("repeatableMove"));
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
        Assert.Equal(new Vector(2, 0), _games.Advance(_a).Positions[_id]);
        Assert.IsType<ReserveReached>(Assert.Single(Tick(Order("Move")).Rejections));
        Assert.Equal(2, handled);
        Assert.Equal(0, a["Fuel"]);
        Assert.Equal(2, b["Fuel"]);
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
    }

    [Fact]
    public void FailedRefuelingUndoStillRestoresSourceAndStopsOnlyTheDamagedBattle()
    {
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        var source = Ship();
        var recipient = Ship(2, 3);
        var write = new IOException("credit");
        var undo = new IOException("undo credit");
        Exception? observed = null;
        Create(_a, Ship(), () => { });
        Create(_b, source, () =>
        {
            Add(_other, recipient);
            Refueling.Register(2, 6, 2);
            Register("Adapters.IFuelBurnable", args => new Tank((IDictionary<string, object>)args[0], () =>
            {
                if (ReferenceEquals(args[0], recipient))
                    throw (int)recipient["Fuel"] == 5 ? write : undo;
            }));
            Register("ExceptionHandler", args => new Run(() => observed = (Exception)args[0]));
        });
        var before = Tick();
        var error = Assert.ThrowsAny<AggregateException>(() => Tick(Transfer()));
        Assert.Same(error, observed);
        Assert.Equal(new Exception[] { write, undo }, error.InnerExceptions);
        Assert.Equal(4, source["Fuel"]);
        Assert.Equal(3, recipient["Fuel"]);
        Assert.Same(before, _games.State(_b));
        Assert.Throws<InvalidOperationException>(() => Tick());
        Assert.Throws<InvalidOperationException>(() => _games.Execute(_b, Pilot, "Move", _id));
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
        Assert.Equal(new Vector(1, 0), _games.Advance(_a, Order("Move")).Positions[_id]);
    }

    [Fact]
    public void MissingAmmoRejectsAssemblyAndEachRepeatReadsTheCurrentBalance()
    {
        var ship = Ship();
        Create(_b, ship, Ammunition.Register);
        Assert.IsType<ArgumentException>(Assert.Single(Tick(Order("Fire")).Rejections));
        ship["Ammo"] = 1;
        Assert.Empty(Tick(Order("Start", "Fire")).Rejections);
        Assert.Equal(1, ship["Ammo"]);
        Assert.Equal(2, Tick().Positions.Count);
        Assert.Equal(0, ship["Ammo"]);
        Assert.Equal(2, Tick().Positions.Count);
        Assert.False(ship.ContainsKey("repeatableFire"));
        Assert.Equal(0, ship["Ammo"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailedLaunchRestoresMagazineQueueAndRegistryBeforeHandler(bool enqueue)
    {
        var ship = Ship();
        ship["Ammo"] = 1;
        var handled = 0;
        var error = new IOException();
        IDictionary<string, object> projectile = null!;
        Create(_b, ship, () =>
        {
            Ammunition.Register();
            var receiver = Ioc.Resolve<ICommandReceiver>("Game.Queue.Receiver");
            Register("Game.Receiver", _ => new Receiver(command =>
            {
                Assert.Equal(0, ship["Ammo"]);
                projectile = Assert.Single(Registry().Values, item => item != ship);
                if (enqueue) receiver.Receive(command);
                throw error;
            }));
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.Same(error, args[0]);
                Assert.Equal(1, ship["Ammo"]);
                Assert.Single(Registry());
                Assert.Empty(Ioc.Resolve<Queue<ICommand>>("Game.Queue"));
                Assert.False(projectile.ContainsKey("Game.Registry.Binding"));
                Assert.False(projectile.ContainsKey("repeatableMove"));
                handled++;
            }));
        });
        Assert.Same(error, Assert.Single(Tick(Order("Fire")).Rejections));
        Assert.Equal(1, handled);
        Assert.Single(Tick().Positions);
    }

    public static class Plugin
    {
        public interface IMagazine { int Bonus { get; set; } }
        public sealed class Reward(IMagazine item) : ICommand
        {
            public void Execute() => item.Bonus++;
        }
    }

    [Fact]
    public void AmmoModuleCannotShadowAnExistingIncompatibleAdapter()
    {
        var games = new LocalGames(() =>
            Ioc.Resolve<CommandGenerator>("CodeGeneration")
                .Register("Commands.Reward", typeof(Plugin.Reward), typeof(Plugin.IMagazine)));
        var error = Assert.Throws<ArgumentException>(() => games.Create(_b, Ammunition.Register));
        Assert.Contains("Adapters.IMagazine", error.Message);
        Assert.Throws<KeyNotFoundException>(() => games.State(_b));
    }

    [Fact]
    public void FailedRepeatSendAfterLaunchRestoresAmmoAndCancelsBothShells()
    {
        var ship = Ship();
        ship["Ammo"] = 1;
        var sends = 0;
        var handled = 0;
        Create(_b, ship, () =>
        {
            Ammunition.Register();
            var receiver = Ioc.Resolve<ICommandReceiver>("Game.Queue.Receiver");
            Register("Game.Receiver", _ => new Receiver(command =>
            {
                receiver.Receive(command);
                if (++sends != 3) return;
                Assert.Equal(0, ship["Ammo"]);
                Assert.Equal(2, Registry().Count);
                Assert.Collection(Ioc.Resolve<Queue<ICommand>>("Game.Queue"), _ => { }, _ => { });
                throw new IOException();
            }));
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.IsType<IOException>(args[0]);
                Assert.Empty(Ioc.Resolve<Queue<ICommand>>("Game.Queue"));
                Assert.False(ship.ContainsKey("repeatableFire"));
                Assert.Equal(1, ship["Ammo"]);
                Assert.Single(Registry());
                handled++;
            }));
        });
        Assert.Empty(Tick(Order("Start", "Fire")).Rejections);
        Assert.Single(Tick().Positions);
        Assert.Equal(1, handled);
        Assert.Single(Tick().Positions);
    }

    [Fact]
    public void LastRoundBuysOneFlightAndBaseGameNeedsNoAmmo()
    {
        var ship = Ship();
        ship["Ammo"] = 1;
        Create(_a, Ship(), () => { });
        Create(_b, ship, Ammunition.Register);
        var fired = Tick(Order("Fire"), Order("Fire"));
        Assert.Equal([OrderStatus.Executed, OrderStatus.Rejected], fired.Orders.Select(o => o.Status));
        Assert.Equal(0, ship["Ammo"]);
        var shot = Assert.Single(fired.Positions.Keys, id => id != _id);
        Assert.Equal(new Vector(2, 0), Tick().Positions[shot]);
        Assert.Equal(3, _games.Advance(_a, Order("Fire"), Order("Fire")).Positions.Count);
    }

    [Theory]
    [InlineData("distance")]
    [InlineData("missingPosition")]
    [InlineData("missingTargetPosition")]
    [InlineData("sourceDimension")]
    [InlineData("dimension")]
    [InlineData("shortage")]
    [InlineData("negative")]
    [InlineData("wrongOwner")]
    [InlineData("sourceRole")]
    [InlineData("recipientRole")]
    [InlineData("noRole")]
    public void RefusalLeavesBothTanksUntouched(string reason)
    {
        var source = Ship(0, reason == "shortage" ? 1 : 4);
        var target = Ship(2, reason == "negative" ? -1 : 3);
        Create(_b, source, () =>
        {
            Add(_other, target);
            Refueling.Register(2, 6, 2);
        });
        switch (reason)
        {
            case "distance": target["Position"] = new Vector(2, 1); break;
            case "missingPosition": source.Remove("Position"); break;
            case "missingTargetPosition": target.Remove("Position"); break;
            case "sourceDimension": source["Position"] = new Vector(1); break;
            case "dimension": target["Position"] = new Vector(1); break;
            case "wrongOwner": target["Owner"] = "stranger"; break;
            case "sourceRole": source["Type"] = "Projectile"; break;
            case "recipientRole": target["Type"] = "Projectile"; break;
            case "noRole": target.Remove("Type"); break;
        }
        var original = (source["Fuel"], target["Fuel"]);
        var result = Tick(Transfer());
        Assert.Single(result.Rejections);
        Assert.Equal(original, (source["Fuel"], target["Fuel"]));
    }

    [Fact]
    public void RefuelRejectsInvalidRequestsAndAllowsExactCapacity()
    {
        var source = Ship();
        var target = Ship(2, 4);
        Create(_b, source, () =>
        {
            Add(_other, target);
            Refueling.Register(2, 6, 2);
        });
        var result = Tick(Order("Refuel"), Order("Refuel", _id, 1), Transfer(0), Transfer(-1),
            Transfer(3), Order("Refuel", Guid.NewGuid(), 1), Order("Refuel", _other, 2.5), Transfer());
        Assert.Equal(7, result.Rejections.Count);
        Assert.Equal(OrderStatus.Executed, result.Orders.Last().Status);
        Assert.Equal(2, source["Fuel"]);
        Assert.Equal(6, target["Fuel"]);
    }

    private sealed class Tank(IDictionary<string, object> item, Action afterWrite) : IFuelBurnable
    {
        public int Fuel
        {
            get => (int)item["Fuel"];
            set
            {
                item["Fuel"] = value;
                afterWrite();
            }
        }
    }

    [Fact]
    public void FailureAfterCreditRollsBackBothTanksBeforeTheHandler()
    {
        var source = Ship();
        var target = Ship(2, 3);
        var failure = new IOException();
        int writes = 0, handled = 0;
        Create(_b, source, () =>
        {
            Add(_other, target);
            Refueling.Register(2, 6, 2);
            Register("Adapters.IFuelBurnable", args => new Tank((IDictionary<string, object>)args[0], () =>
            {
                if (++writes != 2) return;
                Assert.Equal(2, source["Fuel"]);
                Assert.Equal(5, target["Fuel"]);
                throw failure;
            }));
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.Same(failure, args[0]);
                Assert.Equal(4, source["Fuel"]);
                Assert.Equal(3, target["Fuel"]);
                handled++;
            }));
        });
        Assert.Same(failure, Assert.Single(Tick(Transfer()).Rejections));
        Assert.Equal(1, handled);
        Assert.Equal(4, writes);
        _games.Execute(_b, Pilot, "Refuel", _id, _other, 2);
        Assert.Equal(5, target["Fuel"]);
    }

    [Theory]
    [InlineData("recipientPermission")]
    [InlineData("sourcePermission")]
    [InlineData("replace")]
    [InlineData("sourceOwner")]
    [InlineData("recipientOwner")]
    [InlineData("lostOwner")]
    [InlineData("sourceNoLongerShip")]
    [InlineData("targetNoLongerShip")]
    [InlineData("success")]
    public void RefuelRepeatRechecksRoleAccessAndIdentity(string change)
    {
        var source = Ship();
        var target = Ship(2, 3);
        _rights.Clear();
        _rights[_id.ToString()] = ["Start.Refuel", "Replace"];
        _rights[_other.ToString()] = ["ReceiveFuel"];
        Create(_b, source, () =>
        {
            Add(_other, target);
            Refueling.Register(2, 6, 2);
            Register("Commands.Replace", _ => new Run(() =>
            {
                Ioc.Resolve<ICommand>("Game.Registry.Delete", _other).Execute();
                Add(_other, Ship(1));
            }));
        });
        Assert.Empty(Tick(Order("Start", "Refuel", _other, 2)).Rejections);
        switch (change)
        {
            case "recipientPermission": _rights.Remove(_other.ToString()); break;
            case "sourcePermission": _rights.Remove(_id.ToString()); break;
            case "sourceOwner": source["Owner"] = "other"; break;
            case "recipientOwner": target["Owner"] = "other"; break;
            case "lostOwner": target.Remove("Owner"); break;
            case "sourceNoLongerShip": source.Remove("Type"); break;
            case "targetNoLongerShip": target.Remove("Type"); break;
            case "replace": _games.Execute(_b, Pilot, "Replace", _id); break;
        }
        Tick();
        Assert.Equal(change == "success" ? 2 : 4, source["Fuel"]);
        Assert.Equal(change == "success" ? 5 : 3, target["Fuel"]);
        Assert.Equal(change == "success", source.ContainsKey("repeatableRefuel"));
    }

    [Fact]
    public void BothRolesAndTheEntireAmountAreCheckedBeforeWriting()
    {
        var source = Ship();
        var target = Ship(2, 3);
        Create(_b, source, () =>
        {
            Add(_other, target);
            Refueling.Register(2, 6, 2);
        });
        _rights.Clear();
        _rights[_id.ToString()] = ["Refuel"];
        Assert.IsType<UnauthorizedAccessException>(Assert.Single(Tick(Transfer()).Rejections));
        _rights[_other.ToString()] = ["ReceiveFuel"];
        _rights.Remove(_id.ToString());
        Assert.IsType<UnauthorizedAccessException>(Assert.Single(Tick(Transfer()).Rejections));
        _rights[_id.ToString()] = ["Refuel"];
        Assert.Empty(Tick(Transfer()).Rejections);
        Assert.Equal(2, source["Fuel"]);
        Assert.Equal(5, target["Fuel"]);
        Assert.Single(Tick(Transfer()).Rejections);
        Assert.Equal(2, source["Fuel"]);
        Assert.Equal(5, target["Fuel"]);
    }

    [Fact]
    public void FailedMeteorLaunchIsUndoneAndTheNextPeriodStillRuns()
    {
        var attempts = 0;
        var handled = 0;
        Create(_b, Ship(), () =>
        {
            Meteors();
            var receiver = Ioc.Resolve<ICommandReceiver>("Game.Queue.Receiver");
            Register("Game.Receiver", _ => new Receiver(command =>
            {
                receiver.Receive(command);
                if (++attempts == 1) throw new IOException();
            }));
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.IsType<IOException>(args[0]);
                Assert.Single(Registry());
                Assert.Empty(Ioc.Resolve<Queue<ICommand>>("Game.Queue"));
                handled++;
            }));
        });
        for (int i = 1; i < 5; i++) Assert.Single(Tick().Positions);
        Assert.Equal(1, handled);
        Assert.Equal(2, Tick().Positions.Count);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public void VictoryBeforeScheduledSpawnClosesTheSourceAndGame()
    {
        var ship = Ship();
        Create(_b, ship, () =>
        {
            Meteors();
            Register("Battle.Evaluate", _ => Ioc.Resolve<long>("Battle.Time") == 2
                ? BattleOutcome.Victory(Pilot) : BattleOutcome.InProgress);
        });
        Tick();
        var end = Tick(Order("Rotate"));
        Assert.Equal(Pilot, end.Winner);
        Assert.Single(end.Positions);
        Assert.Throws<KeyNotFoundException>(() => Tick());
        Create(_b, ship, () => { });
        Tick();
        Assert.Single(Tick().Positions);
    }

    [Fact]
    public void UntypedObjectsDoNotCountAgainstMeteorLimitAndInputVectorsAreCopied()
    {
        var entry = new Vector(-4, 4);
        var velocity = new Vector(1, 0);
        var marker = new Dictionary<string, object> { ["Position"] = new Vector(0, 0) };
        Create(_b, marker, () => Meteorites.Register(1, 1, 1, entry, velocity, _ => false));
        entry.Coordinates[0] = 100;
        velocity.Coordinates[0] = 200;
        var id = Assert.Single(Tick().Positions.Keys, id => id != _id);
        Assert.Equal(new Vector(-3, 4), Tick().Positions[id]);
    }

    [Fact]
    public void MeteorScheduleSkipsFullPeriodsMovesNextTickAndRemovesOutside()
    {
        Create(_b, Ship(), Meteors);
        Assert.Single(Tick().Positions);
        var second = Tick();
        var first = Assert.Single(second.Positions.Keys, id => id != _id);
        Assert.Equal(new Vector(-4, 4), second.Positions[first]);
        Assert.Equal(new Vector(-3, 4), Tick().Positions[first]);
        Assert.Equal(2, Tick().Positions.Count);
        var fifth = Tick();
        Assert.Equal(3, fifth.Positions.Count);
        Assert.Contains(new Vector(-4, 4), fifth.Positions.Values);
        for (int n = 6; n <= 10; n++)
        {
            var next = Tick();
            Assert.Equal(3, next.Positions.Count);
            Assert.Equal(new Vector(n - 6, 4), next.Positions[first]);
        }
        var eleventh = Tick();
        Assert.DoesNotContain(first, eleventh.Positions.Keys);
        Assert.Equal(2, eleventh.Positions.Count);
        Assert.Equal(2, Tick().Positions.Count);
        Assert.Equal(2, Tick().Positions.Count);
        Assert.Contains(new Vector(-4, 4), Tick().Positions.Values);
    }

    [Fact]
    public void ActivationOrderLifetimeAndRegistryRollbackUseTheSameObject()
    {
        var ship = Ship();
        var a = Ship();
        Create(_a, a, () => ActionEffects.Register(DoubleTurn(null)));
        Create(_b, ship, () =>
        {
            ActionEffects.Register(DoubleTurn(null));
            Register("Commands.Remove", args => new Run(() =>
            {
                Ioc.Resolve<ICommand>("Game.Registry.Delete", _id).Execute();
                if (args.Length > 1) throw new IOException();
            }));
            Register("ExceptionHandler", _ => new Run(() => { }));
        });
        var first = Tick(Order("Rotate"), Order("ActivateEffect", "Double"), Order("Rotate"));
        Assert.Empty(first.Rejections);
        Assert.Equal(new Angle(3, 8), ship["Angle"]);
        _games.Execute(_a, Pilot, "Rotate", _id);
        Assert.Equal(new Angle(1, 8), a["Angle"]);
        Assert.Single(Tick(Order("Remove", "abort")).Rejections);
        Tick(Order("Rotate"));
        Assert.Equal(new Angle(5, 8), ship["Angle"]);
        _games.Execute(_b, Pilot, "Remove", _id);
        Assert.DoesNotContain(ship.Keys, key => key.StartsWith("Game.Lifetime."));
        _games.Finish(_a);
        Create(_a, ship, () => ActionEffects.Register(DoubleTurn(null)));
        _games.Execute(_a, Pilot, "Rotate", _id);
        Assert.Equal(new Angle(6, 8), ship["Angle"]);
        _games.Execute(_a, Pilot, "ActivateEffect", _id, "Double");
        _games.Finish(_a);
        Assert.DoesNotContain(ship.Keys, key => key.StartsWith("Game.Lifetime."));
    }

    [Fact]
    public void DecoratorsWrapInConfiguredOrderAndActivationCanRollBack()
    {
        var ship = Ship();
        var trace = new List<string>();
        ActionEffect Log(string name) => new(name, "Ping", null, (_, inner) => new Run(() =>
        {
            trace.Add("+" + name);
            inner.Execute();
            trace.Add("-" + name);
        }));
        Create(_b, ship, () =>
        {
            ActionEffects.Register(Log("first"), Log("second"));
            Register("Commands.Ping", _ => new Run(() => trace.Add("ping")));
            Register("Commands.Fail", _ => new Run(() =>
            {
                Ioc.Resolve<ICommand>("Commands.ActivateEffect", ship, "first").Execute();
                throw new IOException();
            }));
            Register("ExceptionHandler", _ => new Run(() => { }));
        });
        Assert.Equal(3, Tick(Order("ActivateEffect"), Order("ActivateEffect", "unknown"), Order("Fail")).Rejections.Count);
        Tick(Order("Ping"), Order("ActivateEffect", "second"), Order("ActivateEffect", "first"), Order("Ping"));
        Assert.Equal(["ping", "+first", "+second", "ping", "-second", "-first"], trace);
    }

    [Fact]
    public void FailedHitRestoresTheTargetsActiveEffects()
    {
        var target = Ship(2);
        target["Owner"] = "enemy";
        var handled = 0;
        Create(_b, Ship(), () =>
        {
            Add(_other, target);
            ActionEffects.Register(DoubleTurn(null));
            Register("Game.Registry.Delete", args => new Run(() =>
            {
                var id = (Guid)args[0];
                new DeleteObjectFromRegistryCommand(id).Execute();
                if (id == _other) throw new IOException();
            }));
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.IsType<IOException>(args[0]);
                Assert.Same(target, Registry()[_other]);
                handled++;
            }));
        });
        Assert.Empty(Tick(new LocalOrder("enemy", "ActivateEffect", _other, "Double"), Order("Fire")).Rejections);
        Tick();
        Assert.Equal(1, handled);
        _games.Execute(_b, "enemy", "Rotate", _other);
        Assert.Equal(new Angle(2, 8), target["Angle"]);
    }

    [Fact]
    public void BaseRegistryDoesNotDiscardUnrelatedUserFields()
    {
        var ship = Ship();
        ship["Game.Lifetime.Name"] = "pilot";
        ship["Game.Lifetime.Effect.Double"] = 20;
        Create(_b, ship, () => ActionEffects.Register(DoubleTurn()));
        Tick(Order("Rotate"));
        Assert.Equal(new Angle(1, 8), ship["Angle"]);
        _games.Finish(_b);
        Assert.Equal("pilot", ship["Game.Lifetime.Name"]);
        Assert.Equal(20, ship["Game.Lifetime.Effect.Double"]);
    }

    [Fact]
    public void ActivationCannotOverwriteAnExistingUserValue()
    {
        var ship = Ship();
        ship["Game.Lifetime.Effect.Double"] = "untouched";
        Create(_b, ship, () => ActionEffects.Register(DoubleTurn()));
        Assert.Single(Tick(Order("ActivateEffect", "Double")).Rejections);
        _games.Finish(_b);
        Assert.Equal("untouched", ship["Game.Lifetime.Effect.Double"]);
    }

    [Fact]
    public void DirectActivationUsesPublishedTimeAndRenewalExtendsTheSameEffect()
    {
        var ship = Ship();
        Create(_b, ship, () => ActionEffects.Register(DoubleTurn(2)));
        _games.Execute(_b, Pilot, "ActivateEffect", _id, "Double");
        Assert.Equal(0, _games.State(_b).Number);
        Assert.Empty(Tick(Order("Rotate"), Order("ActivateEffect", "Double")).Rejections);
        Tick(Order("Rotate"));
        Assert.Equal(new Angle(4, 8), ship["Angle"]);
        Tick(Order("Rotate"));
        Assert.Equal(new Angle(5, 8), ship["Angle"]);
    }

    [Fact]
    public void ExistingRepeatUsesEffectForTicksTenThroughTwelve()
    {
        var ship = Ship();
        Create(_b, ship, () => ActionEffects.Register(DoubleTurn()));
        for (int i = 1; i < 9; i++) Tick();
        Assert.Empty(Tick(Order("Start", "Rotate")).Rejections);
        var activation = Tick(Order("ActivateEffect", "Double"));
        Assert.Equal(10, activation.Number);
        Assert.Empty(activation.Rejections);
        Assert.Equal(new Angle(2, 8), ship["Angle"]);
        Tick();
        Tick();
        Assert.Equal(new Angle(6, 8), ship["Angle"]);
        Tick();
        Assert.Equal(new Angle(7, 8), ship["Angle"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FullProfileCanBeInstalledInEitherOrderAndLeavesAUnchanged(bool fuelFirst)
    {
        var a = Ship();
        var b = Ship();
        var target = Ship(2, 3);
        b["Ammo"] = 1;
        b["Speed"] = 1;
        Create(_a, a, () => Add(_other, Ship(2, 3)));
        Create(_b, b, () =>
        {
            Add(_other, target);
            if (fuelFirst) FuelMovement.Register(2);
            ActionEffects.Register(DoubleTurn());
            ComputedVelocity.Register();
            Refueling.Register(2, 6, 2);
            Ammunition.Register();
            Meteors();
            if (!fuelFirst) FuelMovement.Register(2);
        });
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        var first = Tick(Order("Move"), Transfer(), Order("Fire"), Order("ActivateEffect", "Double"), Order("Rotate"));
        Assert.Empty(first.Rejections);
        Assert.Equal(0, b["Fuel"]);
        Assert.Equal(5, target["Fuel"]);
        Assert.Equal(0, b["Ammo"]);
        Assert.Equal(new Angle(2, 8), b["Angle"]);
        Assert.Equal(new Vector(1, 0), first.Positions[_id]);
        var shot = Assert.Single(first.Positions.Keys, id => id != _id && id != _other);

        var control = _games.Advance(_a, Order("Move"), Transfer(), Order("Fire"), Order("ActivateEffect", "Double"), Order("Rotate"));
        Assert.Equal(2, control.Rejections.Count);
        Assert.Equal(4, a["Fuel"]);
        Assert.Equal(new Angle(1, 8), a["Angle"]);
        var second = Tick(Order("Move"), Order("Fire"));
        Assert.Equal(2, second.Rejections.Count);
        Assert.Equal(new Vector(3, 0), second.Positions[shot]);
        var rock = Assert.Single(second.Positions, pair => pair.Value == new Vector(-4, 4)).Key;
        Assert.Equal(3, _games.Advance(_a).Positions.Count);
        var third = Tick(new LocalOrder(Pilot, "Move", rock));
        Assert.IsType<UnauthorizedAccessException>(Assert.Single(third.Rejections));
        Assert.Equal(new Vector(-3, 4), third.Positions[rock]);
        Assert.Equal(new Vector(5, 0), third.Positions[shot]);
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
    }

    [Theory]
    [InlineData("distance")]
    [InlineData("infinite")]
    [InlineData("capacity")]
    [InlineData("amount")]
    [InlineData("radius")]
    [InlineData("nan")]
    [InlineData("origin")]
    [InlineData("velocity")]
    [InlineData("first")]
    [InlineData("period")]
    [InlineData("limit")]
    [InlineData("duration")]
    [InlineData("duplicates")]
    public void InvalidProfileIsRejectedBeforePublication(string reason)
    {
        var ship = Ship();
        Create(_a, Ship(), () => { });
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        Assert.ThrowsAny<ArgumentException>(() => Create(_b, ship, () =>
        {
            Refueling.Register(reason == "distance" ? -1 : reason == "infinite" ? double.PositiveInfinity : 2,
                reason == "capacity" ? 0 : 6, reason == "amount" ? 0 : 2);
            Meteorites.Register(reason == "first" ? 0 : 2, reason == "period" ? 0 : 3, reason == "limit" ? 0 : 2,
                reason == "origin" ? new Vector(1) : new Vector(-4, 4),
                reason == "velocity" ? new Vector(1) : new Vector(1, 0), _ => false,
                reason == "radius" ? 0 : reason == "nan" ? double.NaN : 1);
            if (reason == "duplicates") ActionEffects.Register(DoubleTurn(), DoubleTurn());
            if (reason == "duration") ActionEffects.Register(DoubleTurn(0));
        }));
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
        Assert.Throws<KeyNotFoundException>(() => _games.State(_b));
        Create(_b, ship, () => { });
        Assert.Single(Tick().Positions);
        Assert.Equal(1, _games.Advance(_a).Number);
    }

    [Fact]
    public void PausedNeighbourKeepsItsOwnTimeQueueAndEffect()
    {
        var a = Ship();
        var b = Ship();
        void Rules()
        {
            Meteors();
            ActionEffects.Register(DoubleTurn(2));
        }
        Create(_a, a, Rules);
        Create(_b, b, Rules);
        _games.Execute(_a, Pilot, "ActivateEffect", _id, "Double");
        _games.Execute(_a, Pilot, "Start", _id, "Rotate");
        for (var n = 1; n <= 5; n++) Tick();
        Assert.Equal(0, _games.State(_a).Number);
        Assert.Equal(new Angle(0, 8), a["Angle"]);
        Assert.Single(_games.Advance(_a).Positions);
        Assert.Equal(new Angle(2, 8), a["Angle"]);
        Assert.Equal(2, _games.Advance(_a).Positions.Count);
        Assert.Equal(new Angle(3, 8), a["Angle"]);
        Assert.Equal(3, _games.State(_b).Positions.Count);
    }
}
