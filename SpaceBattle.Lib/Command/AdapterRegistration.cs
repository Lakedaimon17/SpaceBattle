namespace SpaceBattle.Lib.Command;

public static class AdapterRegistration
{
    internal static CommandGenerator CreateGenerator()
    {
        var velocity = PropertyBindings.Key(PropertyBindings.Prefix(typeof(IMovingObject)), nameof(IMovingObject.Velocity), false);
        return new CommandGenerator(new Dictionary<string, Func<object[], object>>
        {
            [velocity] = args => ComputedVelocity.Read((IDictionary<string, object>)args[0])
        });
    }

    public static void Register()
    {
        var generator = CreateGenerator();
        generator.RegisterAdapter(typeof(IMovingObject), generator.PrepareAdapter(typeof(IMovingObject)));
        generator.RegisterAdapter(typeof(IRotatingObject), generator.PrepareAdapter(typeof(IRotatingObject)));
        RegisterCapture();
    }

    private static void RegisterCapture() =>
        LocalGameComposition.Register("Battle.Movement.Capture", args =>
            PositionSnapshot.CaptureMovement(Ioc.Resolve<IMovingObject>("Adapters.IMovingObject", args[0])));

    internal static void RegisterCommands(CommandGenerator generator)
    {
        RegisterCapture();
        LocalGameComposition.Register("Actions.Preparation", _ => new StepPreparation());
        generator.RegisterStep("Commands.Move", typeof(MoveCommand), typeof(IMovingObject), adapter =>
        {
            if (!Ioc.Resolve<StepPreparation>("Actions.Preparation").Active) return;
            var motion = (IMovingObject)adapter;
            _ = motion.Position;
            _ = motion.Velocity;
        });
        generator.RegisterStep("Commands.Rotate", typeof(RotateCommand), typeof(IRotatingObject), adapter =>
        {
            if (!Ioc.Resolve<StepPreparation>("Actions.Preparation").Active) return;
            var rotation = (IRotatingObject)adapter;
            _ = rotation.Angle;
            _ = rotation.AngularVelocity;
        });
    }
}
