namespace SpaceBattle.Lib;

// One publisher per assigned game. Plain local ticks also update the visible frame.
internal sealed class StepPublisher(BattleAssignment assignment)
{
    private IReadOnlyList<StepAnswer> _answers = [];
    internal StepProjection Current { get; private set; } = null!;

    internal void Advance(IReadOnlyList<StepAnswer> answers, Action advance)
    {
        _answers = answers;
        try { advance(); }
        finally { _answers = []; }
    }

    internal void Publish(TickResult tick) =>
        Current = Ioc.Resolve<StepProjection>("Step.Projection", assignment, tick, _answers);
}
