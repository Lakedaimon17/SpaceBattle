namespace SpaceBattle.Lib.Command;

public class RegisterIoCDependencyActionsStop : ICommand
{
    public void Execute() => Register(inactive => inactive);

    internal static void Register(Func<ICommand, ICommand> onCancellation, Func<ActionJournal>? journal = null)
    {
        Ioc.Resolve<App.ICommand>("IoC.Register", "Commands.Empty", (object[] _) => new EmptyCommand()).Execute();
        Ioc.Resolve<App.ICommand>("IoC.Register", "Actions.Stop",
            (Func<object[], object>)(args =>
            {
                args = LocalGameComposition.ActionArguments(args);
                var gameObject = (IDictionary<string, object>)args[0];
                var cmdType = LocalGameComposition.ReadActionName(args, 1);
                return new StopCommand(gameObject, cmdType, onCancellation(Ioc.Resolve<ICommand>("Commands.Empty")),
                    journal?.Invoke());
            })
        ).Execute();
    }
}
