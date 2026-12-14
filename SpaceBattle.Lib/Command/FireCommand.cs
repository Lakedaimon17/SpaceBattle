namespace SpaceBattle.Lib.Command;

public class FireCommand(IDictionary<string, object> ship) : ICommand
{
    public void Execute()
    {
        var projectile = Ioc.Resolve<IDictionary<string, object>>("Fire.Projectile", ship);
        var id = (Guid)projectile["Id"];
        var launch = Ioc.Resolve<ICommand>("Actions.Start", projectile, "Move");
        var remove = Ioc.Resolve<ICommand>("Game.Registry.Delete", id);
        Ioc.Resolve<ICommand>("Game.Registry.Add", id, projectile).Execute();
        try { launch.Execute(); }
        catch { remove.Execute(); throw; }
    }
}
