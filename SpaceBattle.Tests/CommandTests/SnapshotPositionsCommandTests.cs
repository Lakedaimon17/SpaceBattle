using SpaceBattle.Lib;
using SpaceBattle.Lib.Command;

namespace SpaceBattle.Tests;

public class SnapshotPositionsCommandTests : ScopedTest
{
    public SnapshotPositionsCommandTests() => new PositionSnapshot().Register();

    [Fact]
    public void Execute_SavesPositionsToIoC()
    {
        // Arrange
        var registry = new Dictionary<Guid, IDictionary<string, object>>();
        var objId = Guid.NewGuid();
        var obj = new Dictionary<string, object> { ["Position"] = new Vector(1, 2) };
        registry[objId] = obj;

        Ioc.Resolve<App.ICommand>("IoC.Register", "Game.Registry", (Func<object[], object>)(_ => registry)).Execute();

        var command = new SnapshotPositionsCommand();

        // Act
        command.Execute();

        // Assert
        var snapshot = Ioc.Resolve<Dictionary<Guid, Vector>>("Collision.Snapshot");
        Assert.NotNull(snapshot);
        Assert.Equal(new Vector(1, 2), snapshot[objId]);

        obj["Position"] = new Vector(4, 5);
        command.Execute();
        Assert.Equal(new Vector(4, 5), Ioc.Resolve<Dictionary<Guid, Vector>>("Collision.Snapshot")[objId]);
        Assert.Equal(new Vector(1, 2), snapshot[objId]);
    }

    [Fact]
    public void Execute_ObjectsWithoutPosition_AreIgnored()
    {
        var registry = new Dictionary<Guid, IDictionary<string, object>>();
        var objId = Guid.NewGuid();
        var obj = new Dictionary<string, object> { ["Name"] = "NoPosition" };
        registry[objId] = obj;

        Ioc.Resolve<App.ICommand>("IoC.Register", "Game.Registry", (Func<object[], object>)(_ => registry)).Execute();

        var command = new SnapshotPositionsCommand();

        command.Execute();

        var snapshot = Ioc.Resolve<Dictionary<Guid, Vector>>("Collision.Snapshot");
        Assert.False(snapshot.ContainsKey(objId));
    }
}
