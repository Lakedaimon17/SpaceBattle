using SpaceBattle.Lib.Interfaces;

namespace SpaceBattle.Lib.Command;

public class StopCommand : ICommand
{
    private readonly IDictionary<string, object> _gameObject;
    private readonly string _cmdType;

    private readonly ICommand _inactive;
    private readonly ActionJournal? _journal;

    public StopCommand(IDictionary<string, object> gameObject, string cmdType)
        : this(gameObject, cmdType, new EmptyCommand()) { }

    internal StopCommand(IDictionary<string, object> gameObject, string cmdType, ICommand inactive,
        ActionJournal? journal = null)
    {
        _inactive = inactive;
        _journal = journal;
        _gameObject = gameObject;
        _cmdType = cmdType;
    }

    public void Execute()
    {
        var injectableKey = $"repeatable{_cmdType}";
        if (!_gameObject.TryGetValue(injectableKey, out var injectableObj))
        {
            var message = $"Операция {_cmdType} не была начата";
            if (_journal is null) throw new InvalidOperationException(message);
            throw new OrderRejectedException(message);
        }

        var injectable = (ICommandInjectable)injectableObj;
        if (_journal is { Active: true })
        {
            var restore = Ioc.Resolve<Action>("Actions.Capture", injectableObj);
            _journal.Record(() =>
            {
                _gameObject[injectableKey] = injectableObj;
                restore();
            });
        }
        injectable.Inject(_inactive);
        _gameObject.Remove(injectableKey);
    }
}
