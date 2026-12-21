namespace SpaceBattle.Lib;

// One publisher per assigned game. Plain local ticks also update the visible frame.
internal sealed class StepPublisher(BattleAssignment assignment)
{
    private IReadOnlyList<StepAnswer> _answers = [];
    internal StepProjection Current { get; private set; } = null!;

    internal StepReceiver? Pending { get; private set; }

    internal void Begin(StepReceiver step, IReadOnlyList<StepAnswer> answers)
    {
        Pending = step;
        _answers = answers;
    }

    internal void Publish(TickResult tick)
    {
        Current = Ioc.Resolve<StepProjection>("Step.Projection", assignment, tick, _answers);
        Pending = null;
        _answers = [];
    }
}
