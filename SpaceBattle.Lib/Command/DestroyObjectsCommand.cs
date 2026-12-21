namespace SpaceBattle.Lib.Command;

public class DestroyObjectsCommand : ICommand
{
    private readonly Guid _id1;
    private readonly Guid _id2;
    private readonly Func<Guid, Action>? _capture;

    public DestroyObjectsCommand(Guid id1, Guid id2) => (_id1, _id2) = (id1, id2);

    internal DestroyObjectsCommand(Guid id1, Guid id2, Func<Guid, Action> capture)
        : this(id1, id2) => _capture = capture;

    public void Execute()
    {
        var restoreFirst = _capture?.Invoke(_id1);
        var restoreSecond = _capture?.Invoke(_id2);
        try
        {
            Ioc.Resolve<ICommand>("Game.Registry.Delete", _id1).Execute();
            Ioc.Resolve<ICommand>("Game.Registry.Delete", _id2).Execute();
        }
        catch
        {
            restoreSecond?.Invoke();
            restoreFirst?.Invoke();
            throw;
        }
    }
}
