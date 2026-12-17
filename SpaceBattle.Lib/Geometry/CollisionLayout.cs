namespace SpaceBattle.Lib;

internal readonly record struct Block(int Left, int Right, int Bottom, int Top, int Offset)
{
    internal int Index(long x, long y, long vx, long vy, int v)
    {
        if (x < Left || x > Right || y < Bottom || y > Top) return -1;
        int s = 2 * v + 1;
        return checked(Offset + (int)((((x - Left) * (Top - Bottom + 1) + y - Bottom) * s + vx + v) * s + vy + v));
    }
}

internal sealed class CollisionLayout
{
    internal readonly Block[,] Blocks;
    internal readonly int States;
    internal readonly int V;
    internal readonly Bounds[] Extents;

    internal CollisionLayout(CollisionProfile profile)
    {
        V = 2 * profile.MaxMove;
        int count = profile.VariantCount;
        Blocks = new Block[count, count];
        Extents = profile.Variants.Select(Bounds.Of).ToArray();

        int Upper(double max, double min)
        {
            // Round outward even when the subtraction cancels large local coordinates.
            double margin = 1e-14 * (1 + Math.Abs(max) + Math.Abs(min) + V);
            return checked((int)Math.Floor(max - min + V + margin));
        }

        for (int i = 0; i < count; i++)
        for (int j = i; j < count; j++)
        {
            var a = Extents[i];
            var b = Extents[j];
            var block = new Block(-Upper(b.Right, a.Left), Upper(a.Right, b.Left),
                -Upper(b.Top, a.Bottom), Upper(a.Top, b.Bottom), States);
            Blocks[i, j] = block;
            decimal width = Math.Max(0, block.Right - block.Left + 1);
            decimal height = Math.Max(0, block.Top - block.Bottom + 1);
            decimal next = States + width * height * (2 * V + 1) * (2 * V + 1);
            if (next * CollisionTable.Stride + profile.MetadataBudget > CollisionTable.MemoryLimit)
                throw new ArgumentException("Prepared collision index exceeds memory budget.");
            States = (int)next;
        }
    }

    // Only the trusted profile determines allocation sizes and addresses, never the input stream.
    internal byte[] Header(CollisionProfile profile)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write("SBC1"u8);
        writer.Write(profile.Id);
        writer.Write(1); // coordinate units per integer step
        writer.Write(profile.MaxMove);
        writer.Write(CollisionTable.Stride);
        writer.Write(profile.Shapes.Length);
        foreach (var shape in profile.Shapes)
        {
            writer.Write(shape.Version);
            writer.Write(shape.Orientations); // contiguous indices 0..n-1
            writer.Write(shape.Parts.Length);
            foreach (var part in shape.Parts)
            {
                writer.Write(part.X);
                writer.Write(part.Y);
                writer.Write(part.Radius);
            }
        }
        writer.Write(profile.VariantCount);
        writer.Write(States);
        for (int i = 0; i < profile.VariantCount; i++)
        for (int j = i; j < profile.VariantCount; j++)
        {
            var block = Blocks[i, j];
            writer.Write(block.Left);
            writer.Write(block.Right);
            writer.Write(block.Bottom);
            writer.Write(block.Top);
            writer.Write(block.Offset);
        }
        return buffer.ToArray();
    }
}
