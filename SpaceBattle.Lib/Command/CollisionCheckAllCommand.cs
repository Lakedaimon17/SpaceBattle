namespace SpaceBattle.Lib.Command;

public class CollisionCheckAllCommand : ICommand
{
    private readonly CollisionTable? _table;

    public CollisionCheckAllCommand() { }
    public CollisionCheckAllCommand(CollisionTable table) => _table = table;

    public void Execute()
    {
        var registry = Ioc.Resolve<Dictionary<Guid, IDictionary<string, object>>>("Game.Registry");
        var snapshot = Ioc.Resolve<Dictionary<Guid, Vector>>("Collision.Snapshot");
        var grid = Ioc.Resolve<SpatialGrid>("Collision.Grid");

        var active = registry.Where(p => p.Value.ContainsKey("Position")).ToDictionary();
        var starts = active.ToDictionary(p => p.Key,
            p => snapshot.GetValueOrDefault(p.Key, (Vector)p.Value["Position"]));
        var scene = new CollisionScene(new ContactFrame(starts), _table, grid.CellSize);
        foreach (var (id, item) in active)
            scene.Add(id, item, (Vector)item["Position"],
                obj => Ioc.Resolve<IReadOnlyList<Circle>>("Collision.Shape", obj["Type"]));

        foreach (var hit in scene.Detect().Contacts)
        {
            if (ReferenceEquals(active[hit.First], registry.GetValueOrDefault(hit.First)) &&
                ReferenceEquals(active[hit.Second], registry.GetValueOrDefault(hit.Second)))
                Ioc.Resolve<ICommand>("Collision.Handle", hit.First, hit.Second).Execute();
        }
    }
}
