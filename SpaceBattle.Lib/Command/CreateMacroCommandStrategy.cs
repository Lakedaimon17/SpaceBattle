using SpaceBattle.Lib;
using System.Linq;

public class CreateMacroCommandStrategy
{
    private readonly Func<string[]> _steps;

    public CreateMacroCommandStrategy(string commandSpec)
        : this(() => RequiredDependency.Resolve<string[]>(commandSpec)) { }

    internal CreateMacroCommandStrategy(Func<string[]> steps) => _steps = steps;

    public ICommand Resolve(object[] args)
    {
        var commandNames = _steps();

        if (commandNames == null || commandNames.Length == 0)
            throw new Exception("Spec not found or empty");

        var commands = commandNames
            .Select(name => RequiredDependency.Resolve<ICommand>(name, args))
            .ToArray();
        return Ioc.Resolve<ICommand>("Commands.Macro", commands);
    }
}
