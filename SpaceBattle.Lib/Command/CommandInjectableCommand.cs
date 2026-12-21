using SpaceBattle.Lib.Interfaces;

namespace SpaceBattle.Lib.Command;

public class CommandInjectableCommand : ICommand, ICommandInjectable
{
    private ICommand? _command;

    internal Action Capture()
    {
        var current = _command;
        return () => _command = current;
    }

    public void Execute()
    {
        if (_command == null)
        {
            throw new InvalidOperationException("Command was not injected.");
        }

        _command.Execute();
    }

    public void Inject(ICommand command)
    {
        _command = command;
    }
}
