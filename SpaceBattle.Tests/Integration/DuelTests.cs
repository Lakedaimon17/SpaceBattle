using SpaceBattle.Lib;
using SpaceBattle.Lib.Command;

namespace SpaceBattle.Tests;

public class DuelTests : ScopedTest
{
    [Fact]
    public void RotationUsesTheAddressedObjectAndKeepsEarlierAnglesStable()
    {
        var games = new LocalGames();
        var game = Guid.NewGuid();
        var id = Guid.NewGuid();
        var angle = new Angle(1, 8);
        var ship = new Dictionary<string, object> { ["Angle"] = angle, ["AngularVelocity"] = new Angle(1, 8) };
        games.Create(game, () =>
        {
            Ioc.Resolve<ICommand>("Game.Registry.Add", id, ship).Execute();
            Ioc.Resolve<App.ICommand>("IoC.Register", "Authorization.GetPermissions",
                (object[] _) => new Dictionary<string, IEnumerable<string>> { [id.ToString()] = ["Rotate"] }).Execute();
        });
        games.Execute(game, "pilot", "Rotate", id);
        Assert.Equal(new Angle(2, 8), ship["Angle"]);
        var other = Guid.NewGuid();
        games.Create(other, () =>
        {
            var otherShip = new Dictionary<string, object> { ["Angle"] = new Angle(1, 16) };
            Ioc.Resolve<ICommand>("Game.Registry.Add", id, otherShip).Execute();
        });
        Assert.Equal(8, angle.GridSize);
        Assert.Equal(Math.PI / 4, (double)angle);
    }
}
