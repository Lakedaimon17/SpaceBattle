using SpaceBattle.Lib;

namespace SpaceBattle.Tests;

public class CollisionValidationTests
{
    private static CollisionShape Shape(int n = 1, int version = 1) => new(version, n, new Disc(0, 0, .5));

    [Fact]
    public void InvalidOrOversizedCatalogsRejectedBeforeWriting()
    {
        Assert.Throws<ArgumentException>(() => new CollisionShape(1, 1));
        foreach (var part in new Disc[] { new(double.NaN, 0, 1), new(0, double.PositiveInfinity, 1),
                     new(0, 0, -1), new(0, 0, double.MaxValue) })
            Assert.Throws<ArgumentException>(() => new CollisionShape(1, 1, part));
        Assert.Throws<ArgumentException>(() => new CollisionProfile(1, 1));
        Assert.Throws<ArgumentException>(() => new CollisionProfile(1, int.MaxValue, Shape()));
        Assert.Throws<ArgumentException>(() => new CollisionProfile(1, 0, Shape(int.MaxValue)));
        Assert.Throws<ArgumentException>(() => new CollisionProfile(1, 0, Shape(2048)));
        var huge = new CollisionProfile(1, 4, new CollisionShape(1, 1, new Disc(0, 0, 100_000_000)));
        using var output = new MemoryStream();
        Assert.Throws<ArgumentException>(() => CollisionTable.Generate(output, huge));
        Assert.Equal(0, output.Length);
    }

    [Fact]
    public void ValidateBothPathsBeforeDistanceCulling()
    {
        var index = CollisionTableTests.Prepare(new CollisionProfile(2, 1, Shape(2), Shape(4)));
        var a = new CollisionPath(0, new(1, 2), new(0, 0), new(1, 0));
        var b = new CollisionPath(1, new(2, 4), new(3, 0), new(2, 0));
        Assert.Equal(new Contact(1, (1, 0)), index.Query(a, b));
        Assert.Null(index.Query(b, a with { Start = new(-1, 0), End = new(0, 0) }));
        foreach (var bad in new[] { b with { Angle = null }, b with { Angle = new(1, 2) },
            b with { Shape = -1 }, b with { Start = new(1) }, b with { End = new(0, 0, 0) },
            b with { End = new(3, -2) }, b with { Start = new(int.MinValue, 0), End = new(int.MaxValue, 0) } })
            Assert.ThrowsAny<InvalidOperationException>(() => index.Query(a, bad));
    }

    [Fact]
    public void InvalidRecordIsRejectedEvenWithMatchingDigest()
    {
        var profile = new CollisionProfile(1, 0, Shape());
        using var file = new MemoryStream();
        CollisionTable.Generate(file, profile);
        foreach (var (flags, time, x, y) in new[] { (2, 0, 0, 0), (1, -1, 0, 0),
                     (3, 1000001, 32767, 0), (0, 1, 0, 0), (1, 0, 1, 0),
                     (3, 0, 0, 0), (3, 0, -32768, 0), (3, 0, 0, -32768) })
        {
            var data = file.ToArray();
            var payload = data.AsSpan(data.Length - 32 - 9 * 9, 9 * 9);
            payload[0] = (byte)flags;
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(payload[1..], time);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(payload[5..], (short)x);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(payload[7..], (short)y);
            System.Security.Cryptography.SHA256.HashData(payload, data.AsSpan(data.Length - 32));
            Assert.Throws<InvalidDataException>(() => CollisionTable.Load(new MemoryStream(data), profile));
        }
    }

    [Fact]
    public void FileMustMatchExpectedVersionsUnitsGridsRangesAndAllRecords()
    {
        var profile = new CollisionProfile(5, 0, Shape(8));
        using var file = new MemoryStream();
        CollisionTable.Generate(file, profile);
        foreach (var other in new[] { new CollisionProfile(5, 0, Shape(16)), new CollisionProfile(6, 0, Shape(8)),
                     new CollisionProfile(5, 0, Shape(8, 2)), new CollisionProfile(5, 1, Shape(8)) })
            Assert.Throws<InvalidDataException>(() => CollisionTable.Load(new MemoryStream(file.ToArray()), other));

        byte[] bytes = file.ToArray();
        void Invalid(byte[] data) =>
            Assert.Throws<InvalidDataException>(() => CollisionTable.Load(new MemoryStream(data), profile));
        Invalid(bytes[..^33]);
        Invalid([.. bytes, 0]);
        foreach (var offset in new[] { 0, 8, 68, 84, bytes.Length - 33, bytes.Length - 1 })
        {
            var damaged = file.ToArray();
            damaged[offset] ^= 1;
            Invalid(damaged);
        }
    }
}
