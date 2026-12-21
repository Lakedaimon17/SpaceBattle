using SpaceBattle.Lib.Interfaces;

namespace SpaceBattle.Lib.Command;

public class StopCommand : ICommand
{
    private readonly IDictionary<string, object> _gameObject;
    private readonly string _cmdType;

    private readonly ICommand _inactive;

    public StopCommand(IDictionary<string, object> gameObject, string cmdType)
        : this(gameObject, cmdType, new EmptyCommand()) { }

    internal StopCommand(IDictionary<string, object> gameObject, string cmdType, ICommand inactive)
    {
        _inactive = inactive;
        _gameObject = gameObject;
        _cmdType = cmdType;
    }

    public void Execute()
    {
        var injectableKey = $"repeatable{_cmdType}";
        if (!_gameObject.TryGetValue(injectableKey, out var injectableObj))
            throw new InvalidOperationException($"Операция {_cmdType} не была начата");

        var injectable = (ICommandInjectable)injectableObj;
        injectable.Inject(_inactive);
        _gameObject.Remove(injectableKey);
    }
}
