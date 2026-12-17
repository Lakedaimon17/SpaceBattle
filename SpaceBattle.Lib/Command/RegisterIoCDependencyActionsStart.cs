using SpaceBattle.Lib.Interfaces;

namespace SpaceBattle.Lib.Command;

public class RegisterIoCDependencyActionsStart : ICommand
{
    private readonly Func<BattleTick>? _tick;

    public RegisterIoCDependencyActionsStart() { }

    internal RegisterIoCDependencyActionsStart(Func<BattleTick> tick) => _tick = tick;

    public void Execute()
    {
        LocalGameComposition.Register("Game.Action.Decorate", args => args[2]);
        Ioc.Resolve<App.ICommand>("IoC.Register", "Actions.Start", (object[] args) =>
        {
            args = LocalGameComposition.ActionArguments(args);
            var target = (IDictionary<string, object>)args[0];
            var action = LocalGameComposition.ReadActionName(args, 1);
            var receiver = Ioc.Resolve<ICommandReceiver>("Game.Receiver");
            ICommand Build() => LocalGameComposition.ResolveAction(action, target, args[2..]);
            var tick = _tick?.Invoke();
            var step = tick == null ? Build() : Ioc.Resolve<StepPreparation>("Actions.Preparation").Build(Build);
            var moving = tick != null && Ioc.Resolve<bool>("Battle.IsMovement", action);
            return new StartCommand(target, action, receiver,
                () => Ioc.Resolve<bool>("Actions.StepReady", target, action),
                () => step, Ioc.Resolve<Action<ICommand>>("Game.Queue.Withdraw"),
                Ioc.Resolve<ICommand>("Commands.Empty"),
                (shell, executed) => tick?.RecordRepeat(target, action, shell, executed),
                tick == null ? null : (ready, run) => tick.ExecuteAction(ready && moving ? target : null, run),
                tick?.Journal);
        }).Execute();
    }
}
