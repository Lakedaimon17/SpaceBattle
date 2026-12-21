namespace SpaceBattle.Lib;

public class AddObjectToRegistryCommand : ICommand
{
    // Per-instance ownership also covers callers using the public constructor and separate catalogs.
    internal const string Binding = "Game.Registry.Binding";
    private readonly Guid _id;
    private readonly IDictionary<string, object> _object;

    private readonly Action<Guid, IDictionary<string, object>>? _onAdding;

    public AddObjectToRegistryCommand(Guid id, IDictionary<string, object> obj) : this(id, obj, null) { }

    internal AddObjectToRegistryCommand(Guid id, IDictionary<string, object> obj,
        Action<Guid, IDictionary<string, object>>? onAdding)
    {
        _onAdding = onAdding;
        _id = id;
        _object = obj;
    }

    public void Execute()
    {
        var registry = Ioc.Resolve<Dictionary<Guid, IDictionary<string, object>>>("Game.Registry");

        if (registry.ContainsKey(_id))
        {
            throw new InvalidOperationException($"Объект с id {_id} уже существует");
        }

        if (_object.ContainsKey(Binding))
            throw new InvalidOperationException("This object is already bound to a game.");

        _onAdding?.Invoke(_id, _object);
        _object.Add(Binding, _id);
        registry[_id] = _object;
    }
}
