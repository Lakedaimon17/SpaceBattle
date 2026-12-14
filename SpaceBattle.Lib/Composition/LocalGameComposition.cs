using System.Runtime.ExceptionServices;
using SpaceBattle.Lib.Command;
using SpaceBattle.Lib.Interfaces;

namespace SpaceBattle.Lib;

internal static class LocalGameComposition
{
    internal static void Register(string key, Func<object[], object> factory) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", key, factory).Execute();

    private sealed class QueueReceiver(Queue<ICommand> queue) : ICommandReceiver
    {
        public void Receive(ICommand command) => queue.Enqueue(command);
    }

    internal static void RegisterCommon()
    {
        Register("Game.Action.Key", args => $"Commands.{args[0]}");
        Register("Game.Action.Permission", args => args[0] is "Start"
            ? $"Start.{ReadActionName((object[])args[1], 0)}" : (string)args[0]);
        PositionSnapshot.RegisterReader();
        DuelProfile.RegisterCommon();
        AdapterRegistration.Register();
        new RegisterIoCDependencyMoveCommand().Execute();
        new RegisterIoCDependencyRotateCommand().Execute();
        new RegisterIoCDependencyMacroCommand().Execute();
        RegisterIoCDependencyMacroMoveRotate.Register(key => Ioc.Resolve<string[]>("Game.Macro.Steps", key));
        new RegisterIoCDependencySendCommand().Execute();
        new RegisterDependencyCommandInjectableCommand().Execute();
        new RegisterIoCDependencyActionsStart((target, action, shell, executed) =>
            Ioc.Resolve<BattleTick>("Battle.Tick").RecordRepeat(target, action, shell, executed)).Execute();
        RegisterIoCDependencyActionsStop.Register(inactive => new Callback(() =>
        {
            inactive.Execute();
            Ioc.Resolve<BattleTick>("Battle.Tick").SkipCancelledRepeat();
        }));
        new RegisterIoCDependencyFireCommand().Execute();
        new RegisterIoCDependencyAuthCheck().Execute();
        RegisterIoCDependencyGameRegistry.RegisterOperations((id, item) =>
            Ioc.Resolve<BattleTick>("Battle.Tick").ObjectAppearing(id, item));

        Ioc.Resolve<App.ICommand>("IoC.Register", "Authorization.GetPermissions",
            (object[] _) => new Dictionary<string, IEnumerable<string>>()).Execute();
        Ioc.Resolve<App.ICommand>("IoC.Register", "ExceptionHandler",
            (object[] args) => new RethrowCommand((Exception)args[0])).Execute();
        Ioc.Resolve<App.ICommand>("IoC.Register", "Game.Order", (Func<object[], object>)BuildOrder).Execute();
    }

    internal static void RegisterGameState()
    {
        DuelProfile.RegisterState();
        RegisterIoCDependencyGameRegistry.RegisterStorage();
        new PositionSnapshot().RegisterState();
        var queue = new Queue<ICommand>();
        var receiver = new QueueReceiver(queue);
        Register("Game.Queue.Receiver", _ => receiver);
        Ioc.Resolve<App.ICommand>("IoC.Register", "Game.Queue", (object[] _) => queue).Execute();
        Action<ICommand> withdraw = shell =>
        {
            var count = queue.Count;
            for (var i = 0; i < count; i++)
            {
                var queued = queue.Dequeue();
                if (!ReferenceEquals(queued, shell)) queue.Enqueue(queued);
            }
        };
        Ioc.Resolve<App.ICommand>("IoC.Register", "Game.Queue.Withdraw", (object[] _) => withdraw).Execute();
        var tick = Ioc.Resolve<BattleTick>("Battle.Tick");
        Register("Game.Queue.Count", _ => (Func<int>)(() => tick.Stopped ? 0 : queue.Count));
        Ioc.Resolve<App.ICommand>("IoC.Register", "Game.Queue.Take", (object[] _) => queue.Dequeue()).Execute();
    }

    private static ICommand BuildOrder(object[] args)
    {
        var participant = (string)args[0];
        var action = (string)args[1];
        var objectId = (Guid)args[2];
        var parameters = (object[])args[3];

        var permission = Ioc.Resolve<string>("Game.Action.Permission", action, parameters);
        new AuthCommand(participant, permission, objectId.ToString()).Execute();
        var target = Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", objectId);
        if (target.TryGetValue("Owner", out var owner) && !Equals(owner, participant))
            throw new UnauthorizedAccessException("Only the owner can issue orders to this object.");
        return ResolveAction(action, target, parameters);
    }

    internal static object[] ActionArguments(object[] args)
    {
        if (args.Length != 1) return args;
        var order = (IDictionary<string, object>)args[0];
        var parameters = order.TryGetValue("Parameters", out var values) ? (object[])values : [];
        return [order["Object"], order["Action"], .. parameters];
    }

    internal static string ReadActionName(object[] arguments, int index) =>
        arguments.Length > index && arguments[index] is string action && !string.IsNullOrWhiteSpace(action)
            ? action : throw new ArgumentException("Expected a nonempty action name.");

    internal static ICommand ResolveAction(string action, IDictionary<string, object> target, params object[] parameters)
    {
        var key = Ioc.Resolve<string>("Game.Action.Key", action);
        if (key != $"Commands.{action}" && Ioc.Resolve<bool>("Game.Factory.Moves", key)
            && !Ioc.Resolve<bool>("Battle.IsMovement", action))
            throw new InvalidOperationException($"Action {action} must declare movement for {key}.");
        return Ioc.Resolve<ICommand>(key, [target, .. parameters]);
    }

    private sealed class RethrowCommand(Exception error) : ICommand
    {
        public void Execute() => ExceptionDispatchInfo.Capture(error).Throw();
    }
}
