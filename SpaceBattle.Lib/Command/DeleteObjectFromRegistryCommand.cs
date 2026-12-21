namespace SpaceBattle.Lib;

public class DeleteObjectFromRegistryCommand : ICommand
{
    private readonly Guid _id;
    private readonly ActionJournal? _journal;

    public DeleteObjectFromRegistryCommand(Guid id)
    {
        _id = id;
    }

    internal DeleteObjectFromRegistryCommand(Guid id, ActionJournal? journal) : this(id) => _journal = journal;

    public void Execute()
    {
        var registry = Ioc.Resolve<Dictionary<Guid, IDictionary<string, object>>>("Game.Registry");
        if (!registry.TryGetValue(_id, out var target))
        {
            throw new KeyNotFoundException($"Объект с id {_id} не найден");
        }

        _journal?.Record(() =>
        {
            registry[_id] = target;
            target[AddObjectToRegistryCommand.Binding] = _id;
        });
        RegisterIoCDependencyGameRegistry.StopRepeats(target);
        // A nested order in another game must not claim the object while deletion can roll back.
        void Unbind() => RegisterIoCDependencyGameRegistry.Unbind(target);
        if (_journal is { Active: true }) _journal.OnCommit(Unbind);
        else Unbind();
        registry.Remove(_id);
    }
}
