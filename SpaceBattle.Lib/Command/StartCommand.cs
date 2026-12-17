using SpaceBattle.Lib.Interfaces;

namespace SpaceBattle.Lib.Command;

public class StartCommand : ICommand
{
    private readonly IDictionary<string, object> _target;
    private readonly string _action;
    private readonly ICommandReceiver _receiver;
    private readonly Func<bool> _ready;
    private readonly Func<ICommand> _buildStep;
    private readonly Action<ICommand> _withdraw;
    private readonly ICommand _inactive;
    private readonly Action<ICommand, bool> _recordRepeat;
    private readonly Action<bool, Action> _executeStep;
    private readonly ActionJournal? _journal;

    public StartCommand(IDictionary<string, object> gameObject, string cmdType)
        : this(gameObject, cmdType, Receiver(gameObject), () => true,
            () => Ioc.Resolve<ICommand>($"Commands.{cmdType}", gameObject), _ => { }, new EmptyCommand(),
            (_, _) => { }) { }

    internal StartCommand(IDictionary<string, object> target, string action, ICommandReceiver receiver, Func<bool> ready,
        Func<ICommand> buildStep, Action<ICommand> withdraw, ICommand inactive, Action<ICommand, bool> recordRepeat,
        Action<bool, Action>? executeStep = null, ActionJournal? journal = null)
    {
        _target = target;
        _action = action;
        _receiver = receiver;
        _ready = ready;
        _buildStep = buildStep;
        _withdraw = withdraw;
        _inactive = inactive;
        _recordRepeat = recordRepeat;
        _executeStep = executeStep ?? ((_, run) => run());
        _journal = journal;
    }

    private static ICommandReceiver Receiver(IDictionary<string, object> target) =>
        target.TryGetValue("Receiver", out var value) && value is ICommandReceiver receiver
            ? receiver : throw new InvalidOperationException("Missing action receiver.");

    public void Execute()
    {
        var key = $"repeatable{_action}";
        if (_target.ContainsKey(key)) return;
        var step = _buildStep();
        var shell = Ioc.Resolve<ICommand>("Commands.CommandInjectable");
        var injectable = (ICommandInjectable)shell;
        var send = Ioc.Resolve<ICommand>("Commands.Send", shell, _receiver);
        bool IsCurrent() => _target.TryGetValue(key, out var current) && ReferenceEquals(current, shell);
        void Cancel()
        {
            injectable.Inject(_inactive);
            _withdraw(shell);
            if (IsCurrent()) _target.Remove(key);
        }
        injectable.Inject(new Callback(() =>
        {
            if (!IsCurrent()) return;
            try
            {
                var executed = _ready();
                _executeStep(executed, () =>
                {
                    if (executed) step.Execute();
                    if (IsCurrent()) send.Execute();
                    _recordRepeat(shell, executed);
                });
            }
            catch
            {
                Cancel();
                throw;
            }
        }));
        _journal?.Record(() =>
        {
            // A failed initial send already cancels the shell in the local catch.
            if (IsCurrent()) Cancel();
        });
        _target.Add(key, shell);
        try { send.Execute(); }
        catch { Cancel(); throw; }
    }
}

internal sealed class Callback(Action action) : ICommand
{
    public void Execute() => action();
}
