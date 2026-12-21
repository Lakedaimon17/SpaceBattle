using SpaceBattle.Lib;
using SpaceBattle.Tests;

[assembly: Xunit.CollectionBehavior(DisableTestParallelization = true)]

namespace SpaceBattle.Tests;

public class GameRegistryTests : ScopedTest
{
    public GameRegistryTests()
    {
        new RegisterIoCDependencyGameRegistry().Execute();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AddAndGetObject_ShouldWork(bool usePublicConstructor)
    {
        var id = Guid.NewGuid();
        var obj = new Dictionary<string, object> { { "name", "ship" }, { "x", 10 } };

        var addCmd = usePublicConstructor ? new AddObjectToRegistryCommand(id, obj)
            : Ioc.Resolve<ICommand>("Game.Registry.Add", id, obj);
        addCmd.Execute();

        var retrieved = Ioc.Resolve<object>("Game.Registry.GetObject", id);
        Assert.Equal(obj, retrieved);
    }

    [Fact]
    public void GetNonExistent_ShouldThrow()
    {
        var id = Guid.NewGuid();
        Assert.Throws<KeyNotFoundException>(() =>
            Ioc.Resolve<object>("Game.Registry.GetObject", id)
        );
    }

    [Fact]
    public void DeleteObject_ShouldRemove()
    {
        var id = Guid.NewGuid();
        var obj = new Dictionary<string, object> { { "temp", 42 } };

        var addCmd = Ioc.Resolve<ICommand>("Game.Registry.Add", id, obj);
        addCmd.Execute();

        var deleteCmd = Ioc.Resolve<ICommand>("Game.Registry.Delete", id);
        deleteCmd.Execute();

        Assert.Throws<KeyNotFoundException>(() =>
            Ioc.Resolve<object>("Game.Registry.GetObject", id)
        );
    }

    [Fact]
    public void DeleteNonExistent_ShouldThrow()
    {
        var id = Guid.NewGuid();
        var deleteCmd = Ioc.Resolve<ICommand>("Game.Registry.Delete", id);
        Assert.Throws<KeyNotFoundException>(() => deleteCmd.Execute());
    }

    [Fact]
    public void AddSameIdTwice_ShouldThrowException()
    {
        var id = Guid.NewGuid();
        var obj1 = new Dictionary<string, object> { { "value", 1 } };
        var obj2 = new Dictionary<string, object> { { "value", 2 } };

        var addCmd1 = Ioc.Resolve<ICommand>("Game.Registry.Add", id, obj1);
        addCmd1.Execute();

        var addCmd2 = Ioc.Resolve<ICommand>("Game.Registry.Add", id, obj2);
        Assert.Throws<InvalidOperationException>(() => addCmd2.Execute());
    }

    [Fact]
    public void ObjectCanBeDynamicDictionary_AddFields()
    {
        var id = Guid.NewGuid();
        var obj = new Dictionary<string, object>();
        obj["position"] = new Vector(0, 0);
        obj["velocity"] = new Vector(1, 1);

        var addCmd = Ioc.Resolve<ICommand>("Game.Registry.Add", id, obj);
        addCmd.Execute();

        var retrieved = Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", id);
        retrieved["newField"] = "added later";

        Assert.Equal("added later", retrieved["newField"]);
    }
}
