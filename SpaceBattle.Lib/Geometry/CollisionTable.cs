using System.Security.Cryptography;
using static System.Buffers.Binary.BinaryPrimitives;

namespace SpaceBattle.Lib;

public sealed class CollisionTable
{
    internal const int Stride = 9;
    public const int MemoryLimit = 128 * 1024 * 1024;
    private readonly CollisionLayout _layout;
    private readonly byte[] _records;
    public CollisionProfile Profile { get; }
    public int StateCount => _layout.States;
    internal Bounds Extent(CollisionPath path) => _layout.Extents[Profile.Validate(path, true)];

    private CollisionTable(CollisionProfile profile)
    {
        Profile = profile;
        _layout = new CollisionLayout(profile);
        _records = new byte[checked(StateCount * Stride)];
    }

    public static void Generate(Stream output, CollisionProfile profile)
    {
        var table = new CollisionTable(profile);
        var variants = profile.Variants;
        int v = table._layout.V;
        for (int i = 0; i < variants.Length; i++)
        for (int j = i; j < variants.Length; j++)
        {
            var block = table._layout.Blocks[i, j];
            int offset = block.Offset * Stride;
            for (int x = block.Left; x <= block.Right; x++)
            for (int y = block.Bottom; y <= block.Top; y++)
            for (int vx = -v; vx <= v; vx++)
            for (int vy = -v; vy <= v; vy++)
            {
                var contact = ContactSolver.Sweep(variants[i], variants[j], x, y, vx, vy);
                if (contact is { } hit) Encode(table._records.AsSpan(offset, Stride), hit);
                offset += Stride;
            }
        }
        output.Write(table._layout.Header(profile));
        output.Write(table._records);
        output.Write(SHA256.HashData(table._records));
    }

    public static CollisionTable Load(Stream input, CollisionProfile expected)
    {
        var table = new CollisionTable(expected);
        var header = table._layout.Header(expected);
        var actual = new byte[header.Length];
        Span<byte> digest = stackalloc byte[32];
        try
        {
            input.ReadExactly(actual);
            if (!header.AsSpan().SequenceEqual(actual))
                throw new InvalidDataException("Incompatible collision catalog or block directory.");
            input.ReadExactly(table._records);
            input.ReadExactly(digest);
        }
        catch (EndOfStreamException e)
        {
            throw new InvalidDataException("Incomplete collision table.", e);
        }
        if (input.ReadByte() != -1 || !digest.SequenceEqual(SHA256.HashData(table._records)))
            throw new InvalidDataException("Invalid length or digest.");
        for (int offset = 0; offset < table._records.Length; offset += Stride)
            ValidateRecord(table._records.AsSpan(offset, Stride));
        return table;
    }

    private static void ValidateRecord(ReadOnlySpan<byte> record)
    {
        int flags = record[0];
        if (flags is 0 or 1)
        {
            // Only coincident centers at the start can yield a hit without a normal.
            if (ReadInt64LittleEndian(record[1..]) != 0)
                throw new InvalidDataException("Unexpected data for an empty record or coincident centers.");
            return;
        }
        if (flags != 3 || (uint)ReadInt32LittleEndian(record[1..]) > 1_000_000)
            throw new InvalidDataException("Invalid flags or time.");
        long x = ReadInt16LittleEndian(record[5..]), y = ReadInt16LittleEndian(record[7..]);
        // Each rounded component deviates by at most half a unit.
        if (Math.Abs(x * x + y * y - 32767L * 32767) > 46_341)
            throw new InvalidDataException("Invalid normal.");
    }

    public Contact? Query(CollisionPath a, CollisionPath b)
    {
        var key = PairKey.Create(Profile, a, b, true);
        int index = _layout.Blocks[key.A, key.B].Index(key.X, key.Y, key.Vx, key.Vy, _layout.V);
        if (index < 0) return null;
        var record = _records.AsSpan(checked(index * Stride), Stride);
        if (record[0] == 0) return null;
        double time = ReadInt32LittleEndian(record[1..]) / 1e6;
        double scale = key.Reversed ? -32767 : 32767;
        return new Contact(time, record[0] == 1 ? null :
            (ReadInt16LittleEndian(record[5..]) / scale, ReadInt16LittleEndian(record[7..]) / scale));
    }

    private static void Encode(Span<byte> record, Contact hit)
    {
        record[0] = 1;
        WriteInt32LittleEndian(record[1..], (int)Math.Round(hit.Time * 1e6, MidpointRounding.AwayFromZero));
        if (hit.Normal is not { } n) return;
        record[0] = 3;
        WriteInt16LittleEndian(record[5..], (short)Math.Round(n.X * 32767));
        WriteInt16LittleEndian(record[7..], (short)Math.Round(n.Y * 32767));
    }
}
