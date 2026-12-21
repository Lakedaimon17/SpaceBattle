using SpaceBattle.Lib.Interfaces;

namespace SpaceBattle.Lib.Command;

public class RegisterIoCDependencyActionsStart : ICommand
{
    private readonly Action<object, string, ICommand, bool>? _recordRepeat;

    public RegisterIoCDependencyActionsStart() { }

    internal RegisterIoCDependencyActionsStart(Action<object, string, ICommand, bool> recordRepeat) =>
        _recordRepeat = recordRepeat;

    public void Execute() =>
        Ioc.Resolve<App.ICommand>("IoC.Register", "Actions.Start", (object[] args) =>
        {
            args = LocalGameComposition.ActionArguments(args);
            var target = (IDictionary<string, object>)args[0];
            var action = LocalGameComposition.ReadActionName(args, 1);
            var receiver = Ioc.Resolve<ICommandReceiver>("Game.Receiver");
            var step = LocalGameComposition.ResolveAction(action, target, args[2..]);
            return new StartCommand(target, action, receiver,
                () => Ioc.Resolve<bool>("Actions.StepReady", target, action),
                () => step, Ioc.Resolve<Action<ICommand>>("Game.Queue.Withdraw"),
                Ioc.Resolve<ICommand>("Commands.Empty"),
                (shell, executed) => _recordRepeat?.Invoke(target, action, shell, executed),
                _recordRepeat != null && Ioc.Resolve<bool>("Battle.IsMovement", action)
                    ? () => BattleTick.CaptureMovement(target) : null);
        }).Execute();
}
