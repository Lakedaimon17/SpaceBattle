using SpaceBattle.Lib;
using SpaceBattle.Lib.Command;
using SpaceBattle.Lib.Interfaces;

namespace SpaceBattle.Tests;

public sealed class FuelMovementTests : ScopedTest
{
    private readonly LocalGames _games = new();
    private readonly Guid _a = Guid.NewGuid(), _b = Guid.NewGuid(), _id = Guid.NewGuid();

    private sealed class Run(Action execute) : ICommand
    {
        public void Execute() => execute();
    }

    private sealed class Receiver(Action<ICommand> receive) : ICommandReceiver
    {
        public void Receive(ICommand command) => receive(command);
    }

    private sealed class Tank(IDictionary<string, object> ship, Action<int> afterWrite) : IFuelBurnable
    {
        public int Fuel
        {
            get => (int)ship["Fuel"];
            set
            {
                ship["Fuel"] = value;
                afterWrite(value);
            }
        }
    }

    private static void Register(string key, Func<object[], object> factory) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", key, factory).Execute();

    private static Dictionary<string, object> Ship() => new()
    {
        ["Type"] = "Ship", ["Owner"] = "A", ["Radius"] = .25,
        ["Position"] = new Vector(2, 3), ["Velocity"] = new Vector(1, -2),
        ["Angle"] = new Angle(0, 8), ["AngularVelocity"] = new Angle(1, 8)
    };

    private void Create(Guid game, IDictionary<string, object> ship, Action? configure = null)
    {
        _games.Create(game, () =>
        {
            Register("Authorization.GetPermissions", _ =>
                new Dictionary<string, IEnumerable<string>> { [_id.ToString()] = ["*"] });
            Ioc.Resolve<ICommand>("Game.Registry.Add", _id, ship).Execute();
            configure?.Invoke();
        });
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(4, true)]
    [InlineData(4, false)]
    public void PendingDeletionKeepsExclusiveOwnershipUntilCommit(int fuel, bool fail)
    {
        var ship = Ship();
        ship["Fuel"] = fuel;
        var otherId = Guid.NewGuid();
        var blocked = 0;
        var handled = 0;
        Create(_a, Ship(), () =>
        {
            Register("Commands.Accept", args => new Run(() =>
                Ioc.Resolve<ICommand>("Game.Registry.Add", otherId, args[1]).Execute()));
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.IsType<InvalidOperationException>(args[0]);
                blocked++;
            }));
        });
        void Accept() => _games.Execute(_a, "A", "Accept", _id, ship);
        Create(_b, ship, () =>
        {
            FuelMovement.Register(2, "Plugin.Check");
            Register("Plugin.Check", _ => new Run(() =>
            {
                Ioc.Resolve<ICommand>("Game.Registry.Delete", _id).Execute();
                Accept();
                if (fail) throw new IOException();
            }));
            if (fail) Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.IsType<IOException>(args[0]);
                handled++;
            }));
        });

        Accept();
        Assert.Equal(1, blocked);
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        void Move() => _games.Execute(_b, "A", "Move", _id);
        if (fuel < 2) Assert.ThrowsAny<InvalidOperationException>(Move);
        else Move();
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
        Assert.Equal(2, blocked);
        Assert.Equal(fail ? 1 : 0, handled);
        Assert.DoesNotContain(otherId, _games.Advance(_a).Positions.Keys);
        var after = _games.Advance(_b);
        if (fail || fuel < 2)
        {
            Assert.Equal(new Vector(2, 3), after.Positions[_id]);
            Assert.Equal(fuel, ship["Fuel"]);
            Assert.Equal(_id, ship["Game.Registry.Binding"]);
            Accept();
            Assert.Equal(3, blocked);
        }
        else
        {
            Assert.DoesNotContain(_id, after.Positions.Keys);
            Assert.False(ship.ContainsKey("Game.Registry.Binding"));
            Accept();
            Assert.Equal(otherId, ship["Game.Registry.Binding"]);
            Assert.Equal(new Vector(3, 1), _games.Advance(_a).Positions[otherId]);
        }
    }

    private LocalOrder Order(string action, params object[] args) => new("A", action, _id, args);

    [Fact]
    public void UnknownStepFailsAssemblyWithoutExecutingTheFirstCheckOrAffectingA()
    {
        var ship = Ship();
        ship["Fuel"] = 4;
        int checks = 0;
        Create(_a, Ship());
        Create(_b, ship, () =>
        {
            Register("Plugin.Check", _ => new Run(() => checks++));
            FuelMovement.Register(2, "Plugin.Check", "Plugin.Unregistered");
        });
        var result = _games.Advance(_b, Order("Move"), Order("Start", "Move"));
        Assert.Equal(2, result.Rejections.Count);
        Assert.All(result.Rejections, error => Assert.Contains("Plugin.Unregistered", error.Message));
        Assert.Equal(0, checks);
        Assert.Equal(4, ship["Fuel"]);
        Assert.False(ship.ContainsKey("repeatableMove"));
        Assert.Equal(new Vector(3, 1), _games.Advance(_a, Order("Move")).Positions[_id]);
    }

    [Fact]
    public void RejectedCheckDoesNotCallThePositionSetter()
    {
        var ship = Ship();
        ship["Fuel"] = 1;
        var motion = new Moq.Mock<IMovingObject>();
        motion.SetupGet(x => x.Position).Returns((Vector)ship["Position"]);
        Create(_b, ship, () =>
        {
            Register("Adapters.IMovingObject", _ => motion.Object);
            FuelMovement.Register(2);
        });
        var result = _games.Advance(_b, Order("Move"));
        Assert.Equal(OrderStatus.Rejected, Assert.Single(result.Orders).Status);
        motion.VerifySet(x => x.Position = Moq.It.IsAny<Vector>(), Moq.Times.Never);
        motion.VerifyGet(x => x.Velocity, Moq.Times.Never);
    }

    [Fact]
    public void LaterFailureKeepsTheLastCommitAndAnIndependentGameEvenWithMatchingIds()
    {
        var a = Ship();
        var b = Ship();
        b["Fuel"] = 6;
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        var failure = new IOException("second step");
        var events = new List<string>();
        int handled = 0;
        Create(_a, a);
        Create(_b, b, () =>
        {
            FuelMovement.Register(2, "Plugin.Mark");
            Register("Plugin.Mark", _ => new Run(() =>
            {
                var undo = Ioc.Resolve<Action<Action>>("Game.Action.RecordUndo");
                var count = events.Count;
                undo(() => events.RemoveAt(count));
                events.Add("checked");
            }));
            Register("Adapters.IFuelBurnable", _ => new Tank(b, value =>
            {
                if (value != 2) return;
                var scope = Ioc.Resolve<object>("IoC.Scope.Current");
                _games.Execute(_a, "A", "Move", _id);
                Assert.Same(scope, Ioc.Resolve<object>("IoC.Scope.Current"));
                throw failure;
            }));
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.Same(failure, args[0]);
                Assert.Single(events);
                Assert.Equal(new Vector(3, 1), b["Position"]);
                Assert.Equal(4, b["Fuel"]);
                handled++;
            }));
        });
        _games.Advance(_b, Order("Start", "Move"));
        _games.Advance(_b);
        _games.Advance(_b);
        Assert.Equal(1, handled);
        Assert.Equal(new Vector(3, 1), _games.Advance(_b).Positions[_id]);
        Assert.False(b.ContainsKey("repeatableMove"));
        Assert.Equal(new Vector(3, 1), a["Position"]);
        Assert.False(a.ContainsKey("Fuel"));
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MissingOrInvalidBalanceRejectsAssemblyBeforeAnyStepOrLaunch(bool missing)
    {
        var ship = Ship();
        if (!missing) ship["Fuel"] = "two";
        int checks = 0;
        Create(_b, ship, () =>
        {
            Register("Plugin.Check", _ => new Run(() => checks++));
            FuelMovement.Register(2, "Plugin.Check");
        });
        var result = _games.Advance(_b, Order("Move"), Order("Start", "Move"));
        Assert.Equal(2, result.Rejections.Count);
        Assert.All(result.Rejections, error => Assert.IsType<ArgumentException>(error));
        Assert.Equal(0, checks);
        Assert.False(ship.ContainsKey("repeatableMove"));
        Assert.Equal(new Vector(2, 3), _games.Advance(_b).Positions[_id]);
    }

    [Fact]
    public void InvalidTariffDoesNotPublishGameAndDirectShortageLeavesItPlayable()
    {
        var ship = Ship();
        ship["Fuel"] = 1;
        Assert.Throws<ArgumentOutOfRangeException>(() => Create(_b, ship, () => FuelMovement.Register(-1)));
        Create(_b, ship, () => FuelMovement.Register(2));
        Assert.ThrowsAny<InvalidOperationException>(() => _games.Execute(_b, "A", "Move", _id));
        Assert.Equal(1, ship["Fuel"]);
        ship["Fuel"] = 2;
        _games.Execute(_b, "A", "Move", _id);
        Assert.Equal(new Vector(3, 1), ship["Position"]);
        Assert.Equal(0, ship["Fuel"]);
        Assert.Equal(1, _games.Advance(_b).Number);
    }

    [Fact]
    public void FuelIsSelectedByRoleAndAnEmptyShipCanStillFire()
    {
        var ship = Ship();
        ship["Fuel"] = 0;
        var marker = Guid.NewGuid();
        var item = new Dictionary<string, object>
        {
            ["Position"] = new Vector(0, 0), ["Velocity"] = new Vector(0, 1)
        };
        Create(_b, ship, () =>
        {
            FuelMovement.Register(2);
            Ioc.Resolve<ICommand>("Game.Registry.Add", marker, item).Execute();
            Ioc.Resolve<ICommand>("Actions.Start", item, "Move").Execute();
        });
        var first = _games.Advance(_b, Order("Move"), Order("Fire"));
        Assert.Equal([OrderStatus.Rejected, OrderStatus.Executed], first.Orders.Select(o => o.Status));
        var shot = Assert.Single(first.Positions.Keys.Except([_id, marker]));
        var second = _games.Advance(_b);
        Assert.Equal(new Vector(4, 3), second.Positions[shot]);
        Assert.Equal(new Vector(0, 2), second.Positions[marker]);
        Assert.Equal(0, ship["Fuel"]);
    }

    [Fact]
    public void FailedReplacementRestoresContactStartAndWithdrawsOnlyTheNewQueueEntry()
    {
        var ship = Ship();
        var enemy = Ship();
        var enemyId = Guid.NewGuid();
        enemy["Owner"] = "B";
        enemy["Position"] = new Vector(4, 3);
        enemy["Velocity"] = new Vector(-4, 0);
        var substitute = Ship();
        substitute["Position"] = new Vector(30, 30);
        int runs = 0;
        Create(_b, ship, () =>
        {
            Ioc.Resolve<ICommand>("Game.Registry.Add", enemyId, enemy).Execute();
            var receiver = Ioc.Resolve<ICommandReceiver>("Game.Receiver");
            var command = new Run(() => runs++);
            receiver.Receive(command);
            Ioc.Resolve<ICommand>("Actions.Start", enemy, "Move").Execute();
            Register("Commands.Replace", _ => new Run(() =>
            {
                Ioc.Resolve<ICommand>("Game.Registry.Delete", enemyId).Execute();
                Ioc.Resolve<ICommand>("Game.Registry.Add", enemyId, substitute).Execute();
                receiver.Receive(command);
                throw new IOException();
            }));
            Register("ExceptionHandler", _ => new Run(() =>
            {
                var queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
                Assert.Equal(3, queue.Count);
                Assert.Same(command, queue.Peek());
                Assert.Same(enemy["repeatableMove"], queue.ElementAt(1));
                Assert.Same(enemy, Ioc.Resolve<object>("Game.Registry.GetObject", enemyId));
            }));
        });
        var result = _games.Advance(_b, Order("Fire"), Order("Replace"));
        Assert.Single(result.Rejections);
        Assert.Equal(1, runs);
        Assert.Equal("A", result.Winner);
    }

    [Theory]
    [InlineData("direct")]
    [InlineData("order")]
    [InlineData("repeat")]
    public void FailedDebitAfterBothWritesRestoresOnlyTheAddressedStep(string path)
    {
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        var a = Ship();
        var b = Ship();
        b["Fuel"] = 4;
        var failure = new IOException("debit");
        var writes = new List<int>();
        int handled = 0;
        Create(_a, a);
        Create(_b, b, () =>
        {
            FuelMovement.Register(2);
            Register("Adapters.IFuelBurnable", args => new Tank((IDictionary<string, object>)args[0], balance =>
            {
                writes.Add(balance);
                Assert.Equal(new Vector(3, 1), b["Position"]);
                if (writes.Count == 1) throw failure;
            }));
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.Same(failure, args[0]);
                Assert.Equal(new Vector(2, 3), b["Position"]);
                Assert.Equal(4, b["Fuel"]);
                Assert.False(b.ContainsKey("repeatableMove"));
                Assert.Empty(Ioc.Resolve<Queue<ICommand>>("Game.Queue"));
                handled++;
            }));
        });

        if (path == "direct") _games.Execute(_b, "A", "Move", _id);
        else if (path == "order")
            Assert.Same(failure, Assert.Single(_games.Advance(_b, Order("Move")).Rejections));
        else
        {
            _games.Advance(_b, Order("Start", "Move"));
            _games.Advance(_b);
        }
        Assert.Equal(1, handled);
        Assert.Equal([2, 4], writes);
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
        Assert.Equal(new Vector(3, 1), _games.Advance(_a, Order("Move")).Positions[_id]);
        Assert.Equal(new Vector(3, 1), _games.Advance(_b, Order("Move")).Positions[_id]);
        Assert.Equal(2, b["Fuel"]);
        Assert.False(a.ContainsKey("Fuel"));
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedContinuationCancelsOnlyThisRepeatAndRefundsItsStep(bool enqueueFirst)
    {
        var ship = Ship();
        ship["Fuel"] = 6;
        var failure = new IOException("send");
        int sends = 0, handled = 0;
        Create(_b, ship, () =>
        {
            FuelMovement.Register(3);
            var queue = Ioc.Resolve<Queue<ICommand>>("Game.Queue");
            Register("Game.Receiver", _ => new Receiver(command =>
            {
                if (++sends == 3)
                {
                    Assert.Equal(3, ship["Fuel"]);
                    Assert.Equal(new Vector(3, 1), ship["Position"]);
                    if (enqueueFirst) queue.Enqueue(command);
                    throw failure;
                }
                queue.Enqueue(command);
            }));
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.Same(failure, args[0]);
                Assert.Equal(new Vector(2, 3), ship["Position"]);
                Assert.Equal(6, ship["Fuel"]);
                Assert.False(ship.ContainsKey("repeatableMove"));
                Assert.Same(ship["repeatableRotate"], Assert.Single(queue));
                handled++;
            }));
        });
        _games.Advance(_b, Order("Start", "Move"), Order("Start", "Rotate"));
        _games.Advance(_b);
        Assert.Equal(1, handled);
        Assert.Equal(new Angle(1, 8), ship["Angle"]);
        Assert.Equal(new Vector(2, 3), _games.Advance(_b).Positions[_id]);
        Assert.Equal(new Angle(2, 8), ship["Angle"]);
        Assert.Equal(6, ship["Fuel"]);
    }

    [Fact]
    public void RollbackFailurePreservesBothErrorsAndStopsOnlyBDespiteHandler()
    {
        var a = Ship();
        var b = Ship();
        b["Fuel"] = 4;
        var debit = new IOException("write");
        var restore = new InvalidOperationException("restore");
        Exception? observed = null;
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        Create(_a, a);
        Create(_b, b, () =>
        {
            FuelMovement.Register(2);
            Register("Adapters.IFuelBurnable", _ => new Tank(b, value =>
            {
                if (value == 2) throw debit;
                throw restore;
            }));
            Register("ExceptionHandler", args => new Run(() => observed = (Exception)args[0]));
        });
        var error = Assert.ThrowsAny<AggregateException>(() => _games.Advance(_b, Order("Move")));
        Assert.Same(error, observed);
        Assert.Equal(new Exception[] { debit, restore }, error.InnerExceptions);
        Assert.Equal(new Vector(2, 3), b["Position"]);
        Assert.Equal(0, _games.State(_b).Number);
        Assert.Throws<InvalidOperationException>(() => _games.Advance(_b));
        Assert.Equal(new Vector(3, 1), _games.Advance(_a, Order("Move")).Positions[_id]);
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public void OnlyTheConfiguredGameRequiresFuelAndRejectsAnEmptyTank(int amount, bool allowed)
    {
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        var a = Ship();
        var b = Ship();
        b["Fuel"] = amount;
        Create(_a, a);
        Create(_b, b, () => FuelMovement.Register(2));
        var first = _games.Advance(_b, Order("Move"));
        Assert.Equal(allowed ? OrderStatus.Executed : OrderStatus.Rejected, Assert.Single(first.Orders).Status);
        Assert.Equal(allowed ? new Vector(3, 1) : new Vector(2, 3), first.Positions[_id]);
        var next = _games.Advance(_b, Order("Move"));
        Assert.Equal(OrderStatus.Rejected, Assert.Single(next.Orders).Status);
        Assert.Equal(first.Positions[_id], next.Positions[_id]);
        Assert.Equal(allowed ? 0 : 1, b["Fuel"]);
        Assert.Equal(new Vector(3, 1), _games.Advance(_a, Order("Move")).Positions[_id]);
        Assert.False(a.ContainsKey("Fuel"));
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
    }

    [Fact]
    public void OnlyExecutedStepsPayAndPluginReceivesTheSameObjectAndParameters()
    {
        var ship = Ship();
        ship["Fuel"] = 4;
        var calls = new List<int>();
        Create(_b, ship, () =>
        {
            Register("Plugin.Check", args => new Run(() =>
            {
                Assert.Same(ship, args[0]);
                Assert.Equal(new object[] { "port", 7 }, args[1..]);
                calls.Add((int)ship["Fuel"]);
            }));
            FuelMovement.Register(2, "Plugin.Check");
        });
        _games.Advance(_b, Order("Start", "Move", "port", 7));
        Assert.Empty(calls);
        _games.Advance(_b, Order("Move", "port", 7));
        Assert.Equal(2, ship["Fuel"]);
        Assert.Equal(new Vector(4, -1), _games.Advance(_b).Positions[_id]);
        Assert.Equal(0, ship["Fuel"]);
        Assert.Equal(new Vector(4, -1), _games.Advance(_b).Positions[_id]);
        Assert.False(ship.ContainsKey("repeatableMove"));
        _games.Advance(_b);
        Assert.Equal([4, 2, 0], calls);
    }

    private sealed class AlternateMotion(IDictionary<string, object> item) : IMovingObject
    {
        public Vector Position
        {
            get => (Vector)item["Location"];
            set => item["Location"] = value;
        }

        public Vector Velocity => new(1, -2);
    }

    [Fact]
    public void CaptureUsesTheActualAdapterEvenWithAStoredPositionAndNoVelocity()
    {
        var ship = Ship();
        ship["Location"] = new Vector(8, 8);
        ship.Remove("Velocity");
        int failures = 0;
        Create(_b, ship, () =>
        {
            Register("Adapters.IMovingObject", args => new AlternateMotion((IDictionary<string, object>)args[0]));
            Register("Battle.Position.Read", args => ((IDictionary<string, object>)args[0])["Location"]);
            Register("Game.Action.Key", args => args[0] is "Move" ? "Macro.Move" : $"Commands.{args[0]}");
            Register("Specs.Move", _ => new[] { "Commands.Move", "Plugin.Fail" });
            Register("Plugin.Fail", _ => new Run(() =>
            {
                Assert.Equal(new Vector(9, 6), ship["Location"]);
                throw new IOException();
            }));
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.IsType<IOException>(args[0]);
                Assert.Equal(new Vector(8, 8), ship["Location"]);
                Assert.Equal(new Vector(2, 3), ship["Position"]);
                failures++;
            }));
        });
        _games.Execute(_b, "A", "Move", _id);
        _games.Advance(_b, Order("Move"), Order("Start", "Move"));
        Assert.Equal(new Vector(8, 8), _games.Advance(_b).Positions[_id]);
        Assert.Equal(3, failures);
    }

    [Fact]
    public void FailedMacroRestoresRegistryAndActiveRepeatsBeforeHandler()
    {
        var ship = Ship();
        var replacement = Ship();
        var failure = new IOException("last step");
        object original = null!;
        int handled = 0;
        Create(_b, ship, () =>
        {
            Register("Game.Action.Key", args => args[0] is "Move" ? "Macro.Move" : $"Commands.{args[0]}");
            Register("Specs.Move", _ => new[] { "Commands.Move", "Plugin.Replace" });
            Register("Plugin.Replace", args => new Run(() =>
            {
                Assert.Same(ship, args[0]);
                Assert.Equal(new Vector(3, 1), ship["Position"]);
                Ioc.Resolve<ICommand>("Game.Registry.Delete", _id).Execute();
                Ioc.Resolve<ICommand>("Game.Registry.Add", _id, replacement).Execute();
                Ioc.Resolve<ICommand>("Actions.Start", replacement, "Rotate").Execute();
                throw failure;
            }));
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.Same(failure, args[0]);
                Assert.Same(ship, Ioc.Resolve<object>("Game.Registry.GetObject", _id));
                Assert.Equal(_id, ship["Game.Registry.Binding"]);
                Assert.Equal(new Vector(2, 3), ship["Position"]);
                Assert.Same(original, ship["repeatableRotate"]);
                Assert.Same(original, Assert.Single(Ioc.Resolve<Queue<ICommand>>("Game.Queue")));
                Assert.False(replacement.ContainsKey("Game.Registry.Binding"));
                Assert.False(replacement.ContainsKey("repeatableRotate"));
                handled++;
            }));
        });

        _games.Advance(_b, Order("Start", "Rotate"));
        original = ship["repeatableRotate"];
        var result = _games.Advance(_b, Order("Move"));
        Assert.Same(failure, Assert.Single(result.Rejections));
        Assert.Equal(1, handled);
        Assert.Equal(new Angle(1, 8), ship["Angle"]);
        Assert.Equal(new Angle(0, 8), replacement["Angle"]);
    }
}
