namespace SpaceBattle.Lib.Command;

public class SnapshotPositionsCommand : ICommand
{
    public void Execute()
    {
        Ioc.Resolve<PositionSnapshot>("Collision.Snapshot.State").Positions = PositionSnapshot.Capture();
    }
}
