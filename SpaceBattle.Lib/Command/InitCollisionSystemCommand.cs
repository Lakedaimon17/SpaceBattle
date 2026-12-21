namespace SpaceBattle.Lib.Command;

public class InitCollisionSystemCommand : ICommand
{
    public void Execute()
    {
        new PrepareCollisionDataCommand().Execute();
        new LoadCollisionDataCommand().Execute();

        var grid = new SpatialGrid(5.0);
        Ioc.Resolve<App.ICommand>("IoC.Register", "Collision.Grid",
            (Func<object[], object>)(_ => grid)).Execute();

        Ioc.Resolve<App.ICommand>("IoC.Register", "Collision.Handle",
            (Func<object[], object>)(args => new DestroyObjectsCommand((Guid)args[0], (Guid)args[1]))).Execute();

        Ioc.Resolve<App.ICommand>("IoC.Register", "Collision.SnapshotPositions",
            (Func<object[], object>)(_ => new SnapshotPositionsCommand())).Execute();

        Ioc.Resolve<App.ICommand>("IoC.Register", "Collision.CheckAll",
            (Func<object[], object>)(_ => new CollisionCheckAllCommand())).Execute();
    }
}
