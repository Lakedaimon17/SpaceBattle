namespace SpaceBattle.Lib;

public class RegisterIoCDependencyRotateCommand : ICommand
{
    public void Execute() => LocalGameComposition.Register("Commands.Rotate",
        new CommandGenerator().PrepareCommand(typeof(RotateCommand), typeof(IRotatingObject), "Adapters.IRotatingObject"));
}
