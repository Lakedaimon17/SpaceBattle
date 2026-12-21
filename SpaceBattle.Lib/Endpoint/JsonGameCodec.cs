using System.Buffers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpaceBattle.Lib;

public interface IGameCodec
{
    GameReply Decode(ReadOnlySequence<byte> message);
    byte[] Encode(GameReply reply);
}

public sealed class JsonGameCodec : IGameCodec
{
    public const int DefaultMaxBytes = 16 * 1024;
    private const int Version = 1;
    private readonly GameReplySchema _schema;
    private readonly int _maxBytes;
    private readonly JsonSerializerOptions _json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private sealed record Frame(int Version, Guid GameId, [property: JsonRequired] long Step,
        string Action, Guid? ObjectId, OrderParameters? Parameters);

    public JsonGameCodec(GameReplySchema schema, int maxBytes = DefaultMaxBytes)
    {
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        _schema = schema;
        _maxBytes = maxBytes;
    }

    public GameReply Decode(ReadOnlySequence<byte> message)
    {
        CheckSize(message.Length);
        try
        {
            using var document = JsonDocument.Parse(message);
            CheckFields(document.RootElement);
            var frame = document.RootElement.Deserialize<Frame>(_json);
            if (frame is not { Version: Version })
                throw new FormatException("Unsupported game message version.");
            var reply = new GameReply(frame.GameId, frame.Step, frame.Action, frame.ObjectId, frame.Parameters);
            _schema.Validate(reply);
            return reply;
        }
        catch (JsonException error)
        {
            throw new FormatException("Malformed game message.", error);
        }
    }

    // Reject duplicates before deserialization can overwrite a value. Optional fields must be omitted.
    private static void CheckFields(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in element.EnumerateObject())
        {
            if (!seen.Add(FieldName(field)) || field.Value.ValueKind == JsonValueKind.Null)
                throw new FormatException("Duplicate or null field.");
            CheckFields(field.Value);
        }
    }

    private static string FieldName(JsonProperty field)
    {
        // JsonDocument defers decoding property names until they are read.
        try { return field.Name; }
        catch (InvalidOperationException error)
        {
            throw new FormatException("Invalid JSON field name.", error);
        }
    }

    public byte[] Encode(GameReply reply)
    {
        _schema.Validate(reply);
        var frame = new Frame(Version, reply.GameId, reply.Step, reply.Action, reply.ObjectId, reply.Parameters);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(frame, _json);
        CheckSize(bytes.Length);
        return bytes;
    }

    private void CheckSize(long length)
    {
        if (length > _maxBytes) throw new FormatException("Game message is too large.");
    }
}
