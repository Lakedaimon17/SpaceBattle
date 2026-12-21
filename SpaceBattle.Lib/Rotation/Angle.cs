namespace SpaceBattle.Lib;

public class Angle
{
    public int GridSize { get; }

    public int Numerator { get; }

    public Angle(int numerator, int denominator)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(denominator);
        GridSize = denominator;

        Numerator = (int)(((long)numerator % GridSize + GridSize) % GridSize);
    }

    public static Angle operator +(Angle a, Angle b)
    {
        if (a.GridSize != b.GridSize)
            throw new InvalidOperationException("Incompatible angle grids.");
        return new Angle((int)(((long)a.Numerator + b.Numerator) % a.GridSize), a.GridSize);
    }

    public override bool Equals(object? obj)
    {
        return obj is Angle other && Numerator == other.Numerator && GridSize == other.GridSize;
    }

    public static bool operator ==(Angle? a, Angle? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null)
        {
            return false;
        }

        return a.Equals(b);
    }

    public static bool operator !=(Angle? a, Angle? b)
    {
        return !(a == b);
    }

    public override int GetHashCode() => HashCode.Combine(Numerator, GridSize);

    public static implicit operator double(Angle angle)
    {
        return (double)angle.Numerator / angle.GridSize * 2 * Math.PI;
    }
}
