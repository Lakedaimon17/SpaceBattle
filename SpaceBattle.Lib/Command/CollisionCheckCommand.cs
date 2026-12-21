namespace SpaceBattle.Lib.Command;

public class CollisionCheckCommand : ICommand
{
    private readonly Guid _objectId;
    private readonly Vector _oldPosition;
    private readonly Vector _newPosition;
    private readonly string? _objectType;
    private readonly CollisionTable? _table;

    public CollisionCheckCommand(Guid id, Vector oldPos, Vector newPos, CollisionTable table)
    {
        _objectId = id;
        _oldPosition = oldPos;
        _newPosition = newPos;
        _table = table;
    }

    public CollisionCheckCommand(Guid id, Vector oldPos, Vector newPos, string type)
    {
        _objectId = id;
        _oldPosition = oldPos;
        _newPosition = newPos;
        _objectType = type;
    }

    public void Execute()
    {
        var registry = Ioc.Resolve<Dictionary<Guid, IDictionary<string, object>>>("Game.Registry");
        var mine = _table == null ? null : registry[_objectId];

        foreach (var kvp in registry)
        {
            if (kvp.Key == _objectId)
            {
                continue;
            }

            var other = kvp.Value;
            Vector otherPos = (Vector)other["Position"];
            bool collision = CollisionDetector.CheckPair(_table, mine, _oldPosition, _newPosition,
                other, otherPos, otherPos, _objectType);

            if (collision)
            {
                Ioc.Resolve<ICommand>("Collision.Handle", _objectId, kvp.Key).Execute();
                break;
            }
        }
    }
}
