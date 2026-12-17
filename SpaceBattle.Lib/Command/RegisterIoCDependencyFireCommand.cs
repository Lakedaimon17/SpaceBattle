namespace SpaceBattle.Lib.Command;

public readonly record struct FiringPose(Vector Position, Angle Angle);

public class RegisterIoCDependencyFireCommand : ICommand
{
    internal static FiringPose ReadPose(IDictionary<string, object> ship)
    {
        var pose = Ioc.Resolve<FiringPose>("Fire.Pose", ship);
        Ioc.Resolve<ICommand>("Fire.ValidatePose", pose).Execute();
        return pose;
    }

    public void Execute()
    {
        LocalGameComposition.Register("Fire.Pose", args =>
        {
            var ship = (IDictionary<string, object>)args[0];
            var position = ship.TryGetValue("Position", out var point) ? (Vector)point :
                Ioc.Resolve<IMovingObject>("Adapters.IMovingObject", ship).Position;
            var angle = ship.TryGetValue("Angle", out var course) ? (Angle)course :
                Ioc.Resolve<IRotatingObject>("Adapters.IRotatingObject", ship).Angle;
            return new FiringPose(position, angle ?? throw new InvalidOperationException("Missing ship angle."));
        });
        LocalGameComposition.Register("Fire.ValidatePose", args => new Callback(() =>
        {
            if (((FiringPose)args[0]).Position.Dimension != 2)
                throw new ArgumentException("The duel requires a two-dimensional firing position.");
        }));
        LocalGameComposition.Register("Fire.Projectile", args => DuelProfile.Projectile((IDictionary<string, object>)args[0]));
        LocalGameComposition.Register("Fire.Compose", args => args[1]);
        Ioc.Resolve<App.ICommand>("IoC.Register", "Commands.Fire",
            (Func<object[], object>)(args =>
            {
                var ship = (IDictionary<string, object>)args[0];
                DuelProfile.OwnerOf(ship);
                ReadPose(ship);
                return Ioc.Resolve<ICommand>("Fire.Compose", ship, new FireCommand(ship));
            })).Execute();
    }
}
