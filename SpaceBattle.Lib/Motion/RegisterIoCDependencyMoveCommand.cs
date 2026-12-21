namespace SpaceBattle.Lib;

public class RegisterIoCDependencyMoveCommand : ICommand
{
    public void Execute() => LocalGameComposition.Register("Commands.Move",
        new CommandGenerator().PrepareCommand(typeof(MoveCommand), typeof(IMovingObject), "Adapters.IMovingObject"));
}
