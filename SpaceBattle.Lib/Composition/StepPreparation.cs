namespace SpaceBattle.Lib;

// Only the addressed game checks the capabilities of a step before its first send.
internal sealed class StepPreparation
{
    internal bool Active { get; private set; }

    internal ICommand Build(Func<ICommand> build)
    {
        var previous = Active;
        Active = true;
        try { return build(); }
        finally { Active = previous; }
    }
}
