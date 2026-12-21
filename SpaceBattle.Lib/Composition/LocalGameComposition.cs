using System.Runtime.ExceptionServices;
using SpaceBattle.Lib.Command;
using SpaceBattle.Lib.Interfaces;

namespace SpaceBattle.Lib;

internal static class LocalGameComposition
{
    internal static void Register(string key, Func<object[], object> factory) =>
        Ioc.Resolve<App.ICommand>("IoC.Register", key, factory).Execute();

    private sealed class QueueReceiver(BattleTick tick) : ICommandReceiver
    {
        public void Receive(ICommand command)
        {
            tick.RequireSpace(1);
            var queue = tick.Queue;
            var index = queue.Count;
            tick.Journal.Record(() =>
            {
                var count = queue.Count;
                for (var i = 0; i < count; i++)
                {
                    var queued = queue.Dequeue();
                    if (i != index || !ReferenceEquals(command, queued)) queue.Enqueue(queued);
                }
            });
            queue.Enqueue(command);
        }
    }

    internal static void RegisterCommon()
    {
        QuantumExecutor.Register();
        Register("Battle.Execution", args => new Callback((Action)args[0]));
        Register("Game.Action.Key", args => $"Commands.{args[0]}");
        Register("Game.Action.Permission", args => args[0] is "Start"
            ? $"Start.{ReadActionName((object[])args[1], 0)}" : (string)args[0]);
        Register("Authorization.AdditionalTargets", _ => (Action<LocalOrder>)(_ => { }));
        Register("Battle.Completed", _ => (Action<TickResult>)(_ => { }));
        PositionSnapshot.RegisterReader();
        DuelProfile.RegisterCommon();
        ActionEffects.RegisterCommon();
        var generator = AdapterRegistration.CreateGenerator();
        Register("CodeGeneration", _ => generator);
        AdapterRegistration.RegisterCommands(generator);
        FuelMovement.RegisterDefaults();
        new RegisterIoCDependencyMacroCommand().Execute();
        RegisterIoCDependencyMacroMoveRotate.Register(key => Ioc.Resolve<string[]>("Game.Macro.Steps", key));
        new RegisterIoCDependencySendCommand().Execute();
        new RegisterDependencyCommandInjectableCommand().Execute();
        static BattleTick Tick() => Ioc.Resolve<BattleTick>("Battle.Tick");
        new RegisterIoCDependencyActionsStart(Tick).Execute();
        RegisterIoCDependencyActionsStop.Register(inactive => new Callback(() =>
        {
            inactive.Execute();
            Tick().SkipCancelledRepeat();
        }), () => Tick().Journal);
        new RegisterIoCDependencyFireCommand().Execute();
        new RegisterIoCDependencyAuthCheck().Execute();
        RegisterIoCDependencyGameRegistry.RegisterOperations((id, item) =>
        {
            DuelProfile.ValidateAppearance(item);
            Tick().ObjectAppearing(id, item);
        }, () => Tick().Journal);

        Ioc.Resolve<App.ICommand>("IoC.Register", "Authorization.GetPermissions",
            (object[] _) => new Dictionary<string, IEnumerable<string>>()).Execute();
        Register("ExceptionHandler", args => args[0] is OrderRejectedException
            ? Ioc.Resolve<ICommand>("Commands.Empty") : new RethrowCommand((Exception)args[0]));
        Ioc.Resolve<App.ICommand>("IoC.Register", "Game.Order", (Func<object[], object>)BuildOrder).Execute();
    }

    internal static void RegisterGameState()
    {
        DuelProfile.RegisterState();
        var preparation = new StepPreparation();
        Register("Actions.Preparation", _ => preparation);
        RegisterIoCDependencyGameRegistry.RegisterStorage();
        new PositionSnapshot().RegisterState();
        var tick = Ioc.Resolve<BattleTick>("Battle.Tick");
        Register("Battle.Time", _ => tick.Time);
        Register("Battle.BeforeRepeats", _ => (Action<ICommand>)tick.BeforeRepeats.Add);
        Register("Battle.AfterRepeats", _ => (Action<ICommand>)tick.AfterRepeats.Add);
        Register("Battle.AfterContacts", _ => (Action<ICommand>)tick.AfterContacts.Add);
        var reactions = new ReactionRules();
        Register("Battle.Reactions", _ => reactions);
        Register("Game.Action.RecordUndo", _ => (Action<Action>)tick.Journal.Record);
        var queue = tick.Queue;
        var receiver = new QueueReceiver(tick);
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
        Register("Game.Queue.Count", _ => (Func<int>)(() => tick.Stopped ? 0 : queue.Count));
        Ioc.Resolve<App.ICommand>("IoC.Register", "Game.Queue.Take", (object[] _) => queue.Dequeue()).Execute();
    }

    private static ICommand BuildOrder(object[] args)
    {
        var participant = (string)args[0];
        var action = (string)args[1];
        var objectId = (Guid)args[2];
        var parameters = (object[])args[3];

        var target = OrderTarget(participant, action, objectId, parameters);
        return ResolveAction(action, target, parameters);
    }

    // Check the entire incoming batch without constructing commands ahead of their turn.
    internal static void CheckOrder(LocalOrder order)
    {
        OrderTarget(order.Participant, order.Action, order.ObjectId, order.Parameters);
        Ioc.Resolve<Action<LocalOrder>>("Authorization.AdditionalTargets")(order);
    }

    private static IDictionary<string, object> OrderTarget(string participant, string action, Guid objectId,
        object[] parameters)
    {
        var permission = Ioc.Resolve<string>("Game.Action.Permission", action, parameters);
        return AuthorizedTarget(participant, permission, objectId);
    }

    internal static IDictionary<string, object> AuthorizedTarget(string participant, string permission, Guid objectId)
    {
        new AuthCommand(participant, permission, objectId.ToString()).Execute();
        var target = Ioc.Resolve<IDictionary<string, object>>("Game.Registry.GetObject", objectId);
        if (target.TryGetValue("Owner", out var owner) && !Equals(owner, participant))
            throw new UnauthorizedAccessException("Only the owner can issue orders to this object.");
        return target;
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
        var command = Ioc.Resolve<ICommand>(key, [target, .. parameters]);
        return Ioc.Resolve<ICommand>("Game.Action.Decorate", target, action, command);
    }

    private sealed class RethrowCommand(Exception error) : ICommand
    {
        public void Execute() => ExceptionDispatchInfo.Capture(error).Throw();
    }
}
