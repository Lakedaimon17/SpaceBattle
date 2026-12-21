namespace SpaceBattle.Lib;

public class RotateCommand : ICommand
{
    private readonly IRotatingObject RotatingObject;

    public RotateCommand(IRotatingObject rotatingObject)
    {
        RotatingObject = rotatingObject;
    }

    public void Execute()
    {
        var angle = RotatingObject.Angle;
        if (angle == null)
        {
            throw new InvalidOperationException("Cannot get angle");
        }

        var velocity = RotatingObject.AngularVelocity;
        if (velocity == null)
        {
            throw new InvalidOperationException("Cannot get angular velocity");
        }

        if (angle.GridSize != velocity.GridSize)
            throw new OrderRejectedException("Incompatible angle grids.");
        try
        {
            RotatingObject.Angle = angle + velocity;
        }
        catch (OrderRejectedException) { throw; }
        catch
        {
            throw new InvalidOperationException("Cannot change angle");
        }
    }
}
