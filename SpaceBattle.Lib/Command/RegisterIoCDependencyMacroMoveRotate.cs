using SpaceBattle.Lib;

public class RegisterIoCDependencyMacroMoveRotate : ICommand
{
    public void Execute() => Register(key => RequiredDependency.Resolve<string[]>(key));

    internal static void Register(Func<string, string[]> read)
    {
        RegisterAction("Move", read);
        RegisterAction("Rotate", read);
    }

    private static void RegisterAction(string action, Func<string, string[]> read)
    {
        var strategy = new CreateMacroCommandStrategy(() => read($"Specs.{action}"));
        Ioc.Resolve<App.ICommand>("IoC.Register", $"Macro.{action}",
            (Func<object[], object>)strategy.Resolve).Execute();
    }
}
