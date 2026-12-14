namespace SpaceBattle.Lib;

internal sealed class RotatingAdapter(IDictionary<string, object> data) : IRotatingObject
{
    public Angle? Angle
    {
        get => (Angle?)data["Angle"];
        set => data["Angle"] = value!;
    }
    public Angle? AngularVelocity => (Angle?)data["AngularVelocity"];
}
