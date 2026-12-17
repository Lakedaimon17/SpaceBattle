using SpaceBattle.Lib;
using SpaceBattle.Lib.Command;

namespace SpaceBattle.Tests;

public sealed class ReactionTests : ScopedTest
{
    private sealed class Run(Action action) : ICommand
    {
        public void Execute() => action();
    }

    private readonly LocalGames _games = new();
    private static Guid Id(int n) => new(n, 0, 0, new byte[8]);
    private static readonly CollisionTable Table = CollisionTableTests.Prepare(
        new CollisionProfile(36, 4, new CollisionShape(1, 1, new Disc(0, 0, .25)),
            new CollisionShape(1, 1, new Disc(0, 0, 1))));

    private static void Register(string key, Func<object[], object> factory) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", key, factory).Execute();

    private static Dictionary<string, object> Body(int x, int vx, string owner = "A", string type = "Ship") =>
        new()
        {
            ["Type"] = type, ["Owner"] = owner, ["Radius"] = .25,
            ["Position"] = new Vector(x, 0), ["Velocity"] = new Vector(vx, 0)
        };

    private static void Add(int id, IDictionary<string, object> item, bool move = true)
    {
        Ioc.Resolve<ICommand>("Game.Registry.Add", Id(id), item).Execute();
        if (move) Ioc.Resolve<ICommand>("Actions.Start", item, "Move").Execute();
    }

    private void Create(int id, Action configure) => _games.Create(Id(id), () =>
    {
        Register("Authorization.GetPermissions", _ => new Dictionary<string, IEnumerable<string>> { ["*"] = ["*"] });
        Table.Register();
        configure();
    });

    private static LocalOrder Activate(int id, string name) => new("A", "ActivateEffect", Id(id), name);

    [Fact]
    public void SameContactDestroysInOneGameAndReflectsInTheOther()
    {
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        var first = Body(-2, 4);
        var wall = Body(0, 0, "B", "Wall");
        wall["InverseMass"] = 0.0;
        wall.Remove("Velocity");
        Create(1, () =>
        {
            Add(1, Body(-2, 4));
            Add(2, Body(0, 0, "B", "Wall"), false);
            ContactReactions.Destroy("Ship", "Wall");
        });
        Create(0, () =>
        {
            Add(2, wall, false);
            Add(1, first);
            ContactReactions.Bounce("Wall", "Ship");
        });
        var a = _games.Advance(Id(1));
        var b = Tick();
        Assert.Equal(a.Collisions!.Contacts, b.Collisions!.Contacts);
        Assert.Empty(a.Positions);
        Assert.Equal(new Vector(2, 0), b.Positions[Id(1)]);
        Assert.Equal(new Vector(-4, 0), first["Velocity"]);
        Assert.False(wall.ContainsKey("Velocity"));
        var next = Tick();
        Assert.Equal(new Vector(-2, 0), next.Positions[Id(1)]);
        Assert.Equal(new Vector(4, 0), first["Velocity"]);
        Assert.Single(next.Collisions!.Contacts);
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ElasticImpactExchangesOnlyNormalComponentsAndRetainsRepeat(bool fixedWall)
    {
        var a = Body(0, 2);
        var b = Body(1, -1, "B");
        a["Radius"] = b["Radius"] = 1.0;
        a["Velocity"] = new Vector(fixedWall ? 3 : 2, 1);
        if (fixedWall)
        {
            b["InverseMass"] = 0.0;
            b["Velocity"] = new Vector(0, 0);
        }
        Create(0, () =>
        {
            ContactReactions.Bounce("Ship", "Ship");
            Add(1, a);
            Add(2, b, !fixedWall);
        });
        var result = Tick();
        Assert.Equal(new Vector(fixedWall ? 3 : 2, 1), result.Positions[Id(1)]);
        Assert.Equal(new Vector(fixedWall ? -3 : -1, 1), a["Velocity"]);
        Assert.Equal(new Vector(fixedWall ? 0 : 2, 0), b["Velocity"]);
        var after = Tick();
        Assert.Equal(new Vector(fixedWall ? 0 : 1, 2), after.Positions[Id(1)]);
        Assert.Equal(new Vector(fixedWall ? 1 : 2, 0), after.Positions[Id(2)]);
    }

    [Fact]
    public void ComputedVelocityUpdatesOnlySpeedAndCourse()
    {
        var a = Body(0, 0);
        var b = Body(3, 0, "B");
        a.Remove("Velocity");
        b.Remove("Velocity");
        a["Speed"] = 2;
        b["Speed"] = 1;
        a["Angle"] = new Angle(0, 8);
        b["Angle"] = new Angle(4, 8);
        Create(0, () =>
        {
            ComputedVelocity.Register();
            ContactReactions.Bounce("Ship", "Ship");
            Add(1, a);
            Add(2, b);
        });
        var result = Tick();
        Assert.Equal(new Vector(2, 0), result.Positions[Id(1)]);
        Assert.Equal(new Vector(2, 0), result.Positions[Id(2)]);
        Assert.Equal(1, a["Speed"]);
        Assert.Equal(2, b["Speed"]);
        Assert.Equal(new Angle(4, 8), a["Angle"]);
        Assert.Equal(new Angle(0, 8), b["Angle"]);
        Assert.False(a.ContainsKey("Velocity"));
        Assert.False(b.ContainsKey("Velocity"));
        var next = Tick();
        Assert.Equal(new Vector(1, 0), next.Positions[Id(1)]);
        Assert.Equal(new Vector(4, 0), next.Positions[Id(2)]);
    }

    [Theory]
    [InlineData(0, 0, 1, 0, 0)]
    [InlineData(1, -1, 1, 0, -1)]
    [InlineData(1, 1, 0, 0, 1)]
    public void CoincidentSeparatingOrTwoFixedBodiesHaveNoImpulse(int x, int vx, double w, double otherW, int expected)
    {
        var a = Body(0, vx);
        var b = Body(x, 0);
        a["InverseMass"] = w;
        b["InverseMass"] = otherW;
        a["Radius"] = 1.0;
        Create(0, () =>
        {
            ContactReactions.Bounce("Ship", "Ship");
            Add(1, a, false);
            Add(2, b, false);
        });
        Assert.Single(Tick().Collisions!.Contacts);
        Assert.Equal(new Vector(expected, 0), a["Velocity"]);
        Assert.Equal(new Vector(0, 0), b["Velocity"]);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ImpulsesUseFrameVelocityAndRoundOnlyAfterSumming(int secondX)
    {
        var a = Body(0, 2);
        a["Radius"] = 1.0;
        Create(0, () =>
        {
            ContactReactions.Bounce("Ship", "Rock", restitution: .25);
            Add(1, a);
            Add(2, Body(1, 0, "B", "Rock"), false);
            Add(3, Body(secondX, 0, "B", "Rock"), false);
        });
        Tick();
        // Two increments of -1.25 give -0.5. Rounding each increment would give zero.
        Assert.Equal(new Vector(-1, 0), a["Velocity"]);
    }

    [Fact]
    public void GhostSkipsBothEarlierAndTiedTargetBeforeFactorySelection()
    {
        int calls = 0;
        Create(0, () =>
        {
            Add(1, Body(1, 0), false);
            Add(2, Body(2, 0), false);
            Add(3, Body(2, 0), false);
            Add(4, Body(0, 4, "B", "Projectile"));
            ContactReactions.Ghost("Pass", applies: c => c.Second["Type"] is "Projectile");
            Register("Battle.Hit", args =>
            {
                calls++;
                Assert.Equal(Id(3), args[1]);
                return new DestroyObjectsCommand((Guid)args[0], (Guid)args[1]);
            });
        });
        var result = Tick(Activate(1, "Pass"), Activate(2, "Pass"));
        Assert.Empty(result.Rejections);
        Assert.Equal(1, calls);
        Assert.Equal(new[] { Id(1), Id(2) }, result.Positions.Keys.Order());
        Assert.Equal(3, result.Collisions!.Contacts.Count(c => c.Second == Id(4)));
    }

    [Fact]
    public void GhostAndActionDecoratorShareTheClockAndSeeTheAlreadyQueuedMove()
    {
        var calls = new List<long>();
        var moves = new List<long>();
        var a = Body(0, 0);
        Create(0, () =>
        {
            ContactReactions.Ghost("Ghost", 3);
            ContactReactions.Register("Ship", "Ship", ctx =>
            {
                Assert.Same(a, ctx.First);
                return new Run(() => calls.Add(Ioc.Resolve<long>("Battle.Time")));
            });
            ActionEffects.Register(new ActionEffect("Mark", "Move", 3, (_, inner) => new Run(() =>
            {
                moves.Add(Ioc.Resolve<long>("Battle.Time"));
                inner.Execute();
            })));
            Add(1, a);
            Add(2, Body(0, 0), false);
        });
        for (int i = 1; i <= 13; i++)
        {
            var result = i == 10 ? Tick(Activate(1, "Ghost"), Activate(1, "Mark")) : Tick();
            Assert.Empty(result.Rejections);
            Assert.Single(result.Collisions!.Contacts);
        }
        Assert.Equal(new long[] { 10, 11, 12 }, moves);
        Assert.Equal(new long[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 13 }, calls);
    }

    [Fact]
    public void TemporaryBounceOverridesDestructionAndExpiresForTheNextFlight()
    {
        var a = Body(-2, 4);
        var b = Body(0, 0);
        b["InverseMass"] = 0.0;
        Create(0, () =>
        {
            ContactReactions.Bounce("Ship", "Ship", effect: "Shield", duration: 1);
            ContactReactions.Destroy("Ship", "Ship");
            Add(1, a);
            Add(2, b, false);
        });
        Assert.Equal(2, Tick(Activate(2, "Shield")).Positions.Count);
        Assert.Equal(new Vector(-4, 0), a["Velocity"]);
        Assert.Empty(Tick().Positions);
    }

    [Fact]
    public void BounceRejectsLegacyProfileBeforePublication()
    {
        Assert.Throws<InvalidOperationException>(() =>
            _games.Create(Id(0), () => ContactReactions.Bounce("Ship", "Ship")));
        Assert.Throws<KeyNotFoundException>(() => _games.State(Id(0)));
        _games.Create(Id(0), () =>
        {
            ContactReactions.Bounce("Ship", "Ship");
            Table.Register();
        });
        Assert.Equal(0, _games.State(Id(0)).Number);
    }

    private sealed class FailingBody(Dictionary<string, object> values, Action onWrite)
        : Dictionary<string, object>(values), IDictionary<string, object>
    {
        private bool _failed;
        object IDictionary<string, object>.this[string key]
        {
            get => this[key];
            set
            {
                this[key] = value;
                if (key != "Velocity" || _failed) return;
                _failed = true;
                onWrite();
                throw new IOException("Second write failed.");
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SecondWriteFailureRestoresBothBeforeHandlingWithoutFallback(bool handle)
    {
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        var a = Body(0, 2);
        var b = new FailingBody(Body(3, -1, "B"), () => Assert.Equal(new Vector(-1, 0), a["Velocity"]));
        int handled = 0, fallback = 0;
        void Restored()
        {
            Assert.Equal(new Vector(2, 0), a["Velocity"]);
            Assert.Equal(new Vector(-1, 0), b["Velocity"]);
        }
        Create(0, () =>
        {
            ContactReactions.Register("Ship", "Ship", _ => new Run(() => fallback++));
            ContactReactions.Bounce("Ship", "Ship", effect: "Shield");
            Add(1, a);
            Add(2, b);
            if (handle)
                Register("ExceptionHandler", args => new Run(() =>
                {
                    Assert.IsType<IOException>(args[0]);
                    Restored();
                    handled++;
                }));
        });
        var previous = _games.State(Id(0));
        if (handle)
        {
            Assert.Equal(2, Tick(Activate(1, "Shield")).Positions.Count);
            Assert.Equal(1, handled);
            Assert.Equal(new Vector(4, 0), Tick().Positions[Id(1)]);
        }
        else
        {
            Assert.Throws<IOException>(() => Tick(Activate(1, "Shield")));
            Assert.Same(previous, _games.State(Id(0)));
        }
        Restored();
        Assert.Equal(0, fallback);
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
    }

    [Theory]
    [InlineData(-.1)]
    [InlineData(1.1)]
    [InlineData(double.NaN)]
    public void InvalidRestitutionFailsBeforePublication(double restitution)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Create(0, () => ContactReactions.Bounce("Ship", "Ship", restitution)));
        Assert.Throws<KeyNotFoundException>(() => _games.State(Id(0)));
    }

    [Fact]
    public void InvalidDurationsAndConflictingNamesRejectSetup()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Create(0, () => ContactReactions.Ghost("Pass", 0)));
        Assert.Throws<ArgumentException>(() => Create(0, () => ContactReactions.Destroy("Ship", "Wall", duration: 1)));
        Assert.Throws<ArgumentException>(() => Create(0, () =>
        {
            ActionEffects.Register(new ActionEffect("Pass", "Move", 2, (_, action) => action));
            ContactReactions.Ghost("Pass");
        }));
        Assert.Throws<KeyNotFoundException>(() => _games.State(Id(0)));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(double.PositiveInfinity)]
    public void InvalidInverseMassRejectsImpact(double weight)
    {
        var a = Body(0, 2);
        a["InverseMass"] = weight;
        Create(0, () =>
        {
            ContactReactions.Bounce("Ship", "Ship");
            Add(1, a);
            Add(2, Body(3, -1, "B"));
        });
        Assert.Throws<ArgumentOutOfRangeException>(() => Tick());
        Assert.Equal(new Vector(2, 0), a["Velocity"]);
    }

    [Fact]
    public void StationaryParticipantStillNeedsPlanarVelocityForImpulse()
    {
        var b = Body(2, 0, "B");
        b["Velocity"] = new Vector(0, 0, 0);
        Create(0, () =>
        {
            ContactReactions.Bounce("Ship", "Ship");
            Add(1, Body(0, 2));
            Add(2, b, false);
        });
        Assert.Throws<InvalidOperationException>(() => Tick());
    }

    [Fact]
    public void ExcessiveMovementRejectsBothVelocities()
    {
        var a = Body(0, 4);
        var b = Body(3, -4, "B");
        b["InverseMass"] = .5;
        Create(0, () =>
        {
            ContactReactions.Bounce("Ship", "Ship");
            Add(1, a);
            Add(2, b);
        });
        Assert.Throws<InvalidOperationException>(() => Tick());
        Assert.Equal(new Vector(4, 0), a["Velocity"]);
        Assert.Equal(new Vector(-4, 0), b["Velocity"]);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public void CoarseGridRejectsUnrepresentableDirectionAndPreservesCourseAtRest(int vx)
    {
        var a = Body(2, vx, "B", "Rock");
        var b = Body(0, 0);
        b.Remove("Velocity");
        b["Speed"] = 2;
        b["Angle"] = new Angle(0, 1);
        Create(0, () =>
        {
            ComputedVelocity.Register();
            ContactReactions.Bounce("Ship", "Rock");
            Add(1, a);
            Add(2, b);
        });
        if (vx < 0)
        {
            Assert.Throws<InvalidOperationException>(() => Tick());
            Assert.Equal(2, b["Speed"]);
            Assert.Equal(new Vector(vx, 0), a["Velocity"]);
        }
        else
        {
            Tick();
            Assert.Equal(0, b["Speed"]);
            Assert.Equal(new Vector(2, 0), a["Velocity"]);
        }
        Assert.Equal(new Angle(0, 1), b["Angle"]);
        Assert.False(b.ContainsKey("Velocity"));
    }

    [Fact]
    public void GhostOutsideItsScopeDelegatesToRegisteredProjectileReaction()
    {
        var shot = Body(0, 2, "B", "Projectile");
        var target = Body(2, 0);
        Create(0, () =>
        {
            ContactReactions.Ghost("Pass", applies: c => c.First["Type"] is "Ship");
            ContactReactions.Bounce("Ship", "Projectile");
            Add(1, shot);
            Add(2, target);
        });
        Assert.Equal(2, Tick(Activate(2, "Pass")).Positions.Count);
        Assert.Equal(new Vector(0, 0), shot["Velocity"]);
        Assert.Equal(new Vector(2, 0), target["Velocity"]);
    }

    [Fact]
    public void DestructionInSameGroupCancelsPendingWriteForRemovedShip()
    {
        var a = Body(0, 1);
        a["Radius"] = 1.0;
        var wall = Body(1, 0, "B", "Wall");
        wall["InverseMass"] = 0.0;
        Create(0, () =>
        {
            ContactReactions.Bounce("Ship", "Wall");
            ContactReactions.Destroy("Ship", "Rock");
            Add(1, a);
            Add(2, wall, false);
            Add(3, Body(1, 0, "B", "Rock"), false);
        });
        Assert.Equal(Id(2), Assert.Single(Tick().Positions).Key);
        Assert.Equal(new Vector(1, 0), a["Velocity"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SimultaneousMeteorContactsApplyToBothFleets(bool meteorFirst)
    {
        Create(0, () =>
        {
            ContactReactions.Destroy("Ship", "Meteorite");
            Add(1, Body(0, 0), false);
            Add(2, Body(0, 0, "B"), false);
            Add(meteorFirst ? 0 : 3, Body(-2, 4, "M", "Meteorite"));
        });
        var result = Tick();
        Assert.Equal(BattleOutcome.Draw, result.Outcome);
        Assert.Empty(result.Positions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MeteorSourceAllowsIndependentReplacementInEitherOrder(bool sourceFirst)
    {
        var ship = Body(0, 0);
        static void Source() =>
            Meteorites.Register(1, 10, 1, new(-2, 0), new(4, 0), _ => false, radius: 1);
        Create(0, () =>
        {
            if (sourceFirst) Source();
            ContactReactions.Bounce("Ship", "Meteorite");
            if (!sourceFirst) Source();
            Add(1, ship);
        });
        Tick();
        Assert.Equal(2, Tick().Positions.Count);
        Assert.Equal(new Vector(4, 0), ship["Velocity"]);
        Assert.Equal(new Vector(4, 0), Tick().Positions[Id(1)]);
    }

    [Fact]
    public void CustomReactionRollsBackInOneGameWhileNeighbourKeepsItsOwnRule()
    {
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        var first = Body(0, 0);
        var second = Body(0, 0);
        int handled = 0, committed = 0;
        Create(0, () =>
        {
            ContactReactions.Destroy("Ship", "Ship");
            Add(1, first, false);
            Add(2, Body(0, 0), false);
        });
        Create(1, () =>
        {
            Add(1, second, false);
            Add(2, Body(0, 0), false);
            ContactReactions.Register("Ship", "Ship", context => new Run(() =>
            {
                Assert.Same(second, context.First);
                Ioc.Resolve<Action<Action>>("Game.Action.RecordUndo")(() => context.First.Remove("Marked"));
                context.First["Marked"] = true;
                if (handled == 0) throw new IOException();
            }));
            Register("ExceptionHandler", args => new Run(() =>
            {
                Assert.IsType<IOException>(args[0]);
                Assert.False(second.ContainsKey("Marked"));
                handled++;
            }));
            Register("Battle.Evaluate", args =>
            {
                if (args[0] is BattleChange { Reactions: { } reactions })
                {
                    Assert.Equal(Id(1), Assert.Single(reactions).First);
                    committed++;
                }
                return BattleOutcome.InProgress;
            });
        });
        Assert.Equal(2, _games.Advance(Id(1)).Positions.Count);
        Assert.Equal(1, handled);
        Assert.Equal(0, committed);
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
        Assert.Empty(Tick().Positions);
        Assert.False(first.ContainsKey("Marked"));
        Assert.Equal(2, _games.Advance(Id(1)).Positions.Count);
        Assert.Equal(true, second["Marked"]);
        Assert.Equal(1, committed);
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
    }

    [Fact]
    public void LaterReplacementExpiresIntoEarlierEffectThenIntoDefault()
    {
        var calls = new List<string>();
        Create(0, () =>
        {
            ContactReactions.Register("Ship", "Ship", _ => new Run(() => calls.Add("default")));
            ContactReactions.Register("Ship", "Ship", _ => new Run(() => calls.Add("long")), "Long", 2);
            ContactReactions.Register("Ship", "Ship", _ => new Run(() => calls.Add("short")), "Short", 1);
            Add(1, Body(0, 0), false);
            Add(2, Body(0, 0), false);
        });
        Tick(Activate(2, "Short"), Activate(1, "Long"));
        Tick();
        Tick();
        Assert.Equal(new[] { "short", "long", "default" }, calls);
    }

    private TickResult Tick(params LocalOrder[] orders) => _games.Advance(Id(0), orders);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void MeteorCrossingShipOnExitIsProcessedBeforeRetirement(bool prepared)
    {
        _games.Create(Id(0), () =>
        {
            if (prepared) Table.Register();
            Add(1, Body(0, 0), false);
            Add(2, Body(20, 0, "B"), false);
            Meteorites.Register(1, 10, 1, new(-2, 0), new(4, 0), point => point.Coordinates[0] > 1, radius: 1);
        });
        Assert.Equal(3, Tick().Positions.Count);
        var end = Tick();
        Assert.Equal("B", end.Winner);
        Assert.Equal(Id(2), Assert.Single(end.Positions).Key);
    }
}
