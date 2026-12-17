using SpaceBattle.Lib;

namespace SpaceBattle.Tests;

public sealed class CodeGenerationFactoryTests : ScopedTest
{
    private readonly CommandGenerator _generator = new();
    private const string Key = "Adapters.IMovingObject";

    private Func<object[], object> MoveFactory(string key = Key) =>
        _generator.PrepareCommand(typeof(MoveCommand), typeof(IMovingObject), key);

    [Fact]
    public void StandaloneModuleCreatesIndependentAdaptersAndCommands()
    {
        _generator.Register("Commands.Move", typeof(MoveCommand), typeof(IMovingObject));
        var adapt = _generator.PrepareAdapter(typeof(IMovingObject));
        Assert.Same(adapt, _generator.PrepareAdapter(typeof(IMovingObject)));
        var first = new Dictionary<string, object> { ["Velocity"] = new Vector(2, 0) };
        var second = new Dictionary<string, object> { ["Position"] = new Vector(8, 1) };
        var a = Assert.IsAssignableFrom<IMovingObject>(adapt([first]));
        var b = Assert.IsAssignableFrom<IMovingObject>(adapt([second]));
        Assert.NotSame(a, b);
        Assert.False(a.GetType().GetProperty("Velocity")!.CanWrite);
        a.Position = new Vector(1, 1);
        Assert.Equal(a.Position, first["Position"]);
        var factory = MoveFactory();
        var command = Assert.IsType<MoveCommand>(factory([first]));
        Assert.NotSame(command, factory([first]));
        command.Execute();
        Assert.Equal(new Vector(3, 1), a.Position);
        Assert.Equal(new Vector(8, 1), b.Position);
    }

    [Fact]
    public void ParallelRequestsShareOnlyMatchingFactories()
    {
        var requests = Enumerable.Range(0, 32).AsParallel().Select(_ =>
            (_generator.PrepareAdapter(typeof(IMovingObject)), MoveFactory())).ToArray();
        Assert.All(requests, pair =>
        {
            Assert.Same(requests[0].Item1, pair.Item1);
            Assert.Same(requests[0].Item2, pair.Item2);
        });
        Assert.NotSame(requests[0].Item1, _generator.PrepareAdapter(typeof(IMovingObject), "Alternate"));
        Assert.NotSame(requests[0].Item2, MoveFactory("Alternate"));
    }

    [Fact]
    public void AdapterCreatedInCommonScopeReadsEachGamesStrategy()
    {
        IMovingObject shared = null!;
        var item = new Dictionary<string, object> { ["Velocity"] = new Vector(1, 0) };
        var games = new LocalGames(() => shared = Ioc.Resolve<IMovingObject>(Key, item));
        games.Create(Guid.NewGuid(), () =>
        {
            PropertyBindings.Getter<IMovingObject, Vector>("Velocity", _ => new Vector(0, 2));
            Assert.Equal(new Vector(0, 2), shared.Velocity);
        });
        games.Create(Guid.NewGuid(), () => Assert.Equal(item["Velocity"], shared.Velocity));
    }

    [Fact]
    public void FactoriesRejectInvalidTargetsAndBlankKeys()
    {
        var adapt = _generator.PrepareAdapter(typeof(IMovingObject));
        Assert.Throws<ArgumentException>(() => adapt([]));
        Assert.Throws<ArgumentException>(() => MoveFactory()([42]));
        Assert.Throws<ArgumentException>(() => MoveFactory(" "));
        Assert.Throws<ArgumentException>(() => _generator.PrepareAdapter(typeof(IMovingObject), ""));
        Assert.Throws<ArgumentException>(() => _generator.Register("", typeof(MoveCommand), typeof(IMovingObject)));
    }

    [Fact]
    public void AdaptHookReceivesTheActualInstanceOncePerResolution()
    {
        var seen = new List<object>();
        _generator.Register("Commands.Move", typeof(MoveCommand), typeof(IMovingObject), seen.Add);
        var target = new Dictionary<string, object> { ["Velocity"] = new Vector(1, 0) };
        var first = Ioc.Resolve<IMovingObject>(Key, target);
        Assert.Same(first, Assert.Single(seen));
        first.Position = new Vector(0, 0);
        var move = Ioc.Resolve<ICommand>("Commands.Move", target);
        Assert.Equal(2, seen.Count);
        Assert.NotSame(first, seen[1]);
        move.Execute();
        Assert.Equal(new Vector(1, 0), first.Position);
        Assert.Equal(2, seen.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StandaloneShipAdaptersRecomputeInsteadOfUsingStaleVelocity(bool generated)
    {
        var item = new Dictionary<string, object>
        {
            ["Type"] = "Ship", ["Angle"] = new Angle(0, 8),
            ["Speed"] = 3, ["Velocity"] = new Vector(99, 99)
        };
        SpaceBattle.Lib.Command.AdapterRegistration.Register();
        IMovingObject motion = generated ? Ioc.Resolve<IMovingObject>(Key, item)
            : new SpaceBattle.Lib.Command.MovingObjectAdapter(item);
        Assert.Equal(new Vector(3, 0), motion.Velocity);
        item["Angle"] = new Angle(6, 8);
        item["Speed"] = 2;
        Assert.Equal(new Vector(0, -2), motion.Velocity);
        Assert.Equal(new Vector(99, 99), item["Velocity"]);
    }

    private interface IHidden { int Value { get; } }
    public interface IOpen<T> { T Value { get; } }
    public interface IInherited : IMovingObject { }
    public interface IEmpty { }
    public interface IMethod { int Value { get; } void Reset(); }
    public interface IEvent { int Value { get; } event Action Changed; }
    public interface IIndexer { int this[int index] { get; } }
    public interface IStatic { static abstract int Value { get; } }
    public interface IInit { int Value { get; init; } }
    public interface ISpan { Span<int> Values { get; } }
    public interface IReference { ref int Value { get; } }

    [Theory]
    [InlineData(typeof(string))]
    [InlineData(typeof(IHidden))]
    [InlineData(typeof(IOpen<>))]
    [InlineData(typeof(IInherited))]
    [InlineData(typeof(IEmpty))]
    [InlineData(typeof(IMethod))]
    [InlineData(typeof(IEvent))]
    [InlineData(typeof(IIndexer))]
    [InlineData(typeof(IStatic))]
    [InlineData(typeof(IInit))]
    [InlineData(typeof(ISpan))]
    [InlineData(typeof(IReference))]
    public void InvalidAbilityIsRejectedBeforeEmission(Type ability)
    {
        var error = Assert.Throws<ArgumentException>(() => _generator.PrepareAdapter(ability));
        Assert.Contains(ability.Name, error.Message);
    }

    public abstract class AbstractCommand : ICommand { public abstract void Execute(); }
    public class OpenCommand<T> : ICommand { public void Execute() { } }
    public class Ambiguous : ICommand
    {
        public Ambiguous() { }
        public Ambiguous(IMovingObject target) { }
        public void Execute() { }
    }
    public class NoArguments : ICommand { public void Execute() { } }

    [Theory]
    [InlineData(typeof(string))]
    [InlineData(typeof(AbstractCommand))]
    [InlineData(typeof(OpenCommand<>))]
    [InlineData(typeof(Ambiguous))]
    [InlineData(typeof(NoArguments))]
    [InlineData(typeof(RotateCommand))]
    public void InvalidConstructorIdentifiesCommandAndAbility(Type command)
    {
        var error = Assert.Throws<ArgumentException>(() =>
            _generator.PrepareCommand(command, typeof(IMovingObject), Key));
        Assert.Contains(command.Name, error.Message);
        Assert.Contains(nameof(IMovingObject), error.Message);
    }
}
