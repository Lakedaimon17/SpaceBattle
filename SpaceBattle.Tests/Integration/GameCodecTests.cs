using System.Buffers;
using System.Text;
using SpaceBattle.Lib;

namespace SpaceBattle.Tests;

public sealed class GameCodecTests : ScopedTest
{
    private const string Game = "01234567-89ab-cdef-0123-456789abcdef";
    private const string Ship = "11111111-2222-3333-4444-555555555555";
    private const string Target = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private const string Header = "{\"version\":1,\"gameId\":\"" + Game + "\",\"step\":0,";
    private const string Skip = Header + "\"action\":\"Skip\"}";
    private const string Fire = Header + "\"action\":\"Fire\",\"objectId\":\"" + Ship + "\",\"parameters\":{}}";

    private readonly GameReplySchema _schema = new();
    private readonly IGameCodec _codec;

    public GameCodecTests()
    {
        GameCodecs.RegisterJson(_schema);
        _codec = Ioc.Resolve<IGameCodec>("Endpoint.Codec");
    }

    private static ReadOnlySequence<byte> Bytes(string text) => new(Encoding.UTF8.GetBytes(text));

    [Fact]
    public void SkipHasNoShipOrParametersAndFireHasAnEmptyParameterObject()
    {
        var skip = new GameReply(Guid.Parse(Game), 0, "Skip");
        var fire = new GameReply(Guid.Parse(Game), 0, "Fire", Guid.Parse(Ship), new());
        Assert.Equal(skip, _codec.Decode(Bytes(Skip)));
        Assert.Equal(fire, _codec.Decode(Bytes(Fire)));
        Assert.Equal(Skip, Encoding.UTF8.GetString(_codec.Encode(skip)));
        Assert.Equal(Fire, Encoding.UTF8.GetString(_codec.Encode(fire)));
    }

    [Theory]
    [InlineData("Move", null)]
    [InlineData("Rotate", null)]
    [InlineData("Fire", null)]
    [InlineData("Refuel", null)]
    [InlineData("Start", "Move")]
    [InlineData("Start", "Rotate")]
    [InlineData("Start", "Fire")]
    [InlineData("Start", "Refuel")]
    [InlineData("Stop", "Move")]
    [InlineData("Stop", "Refuel")]
    public void ActionsPreserveTypedParameters(string action, string? nested)
    {
        var parameters = action == "Refuel" || (action == "Start" && nested == "Refuel")
            ? new OrderParameters(nested, Guid.Parse(Target), 2) : new OrderParameters(nested);
        var order = new GameReply(Guid.Parse(Game), long.MaxValue, action, Guid.Parse(Ship), parameters);
        Assert.Equal(order, _codec.Decode(new(_codec.Encode(order))));
    }

    [Fact]
    public void ReorderedPropertiesEscapesAndGuidCaseHaveOneNormalForm()
    {
        var text = $$$"""
            {"parameters":{"amount":2,"targetId":"{{{Target.ToUpperInvariant()}}}","action":"Refuel"},
             "objectId":"{{{Ship}}}","action":"St\u0061rt","step":7,"gameId":"{{{Game}}}","version":1}
            """;
        var expected = new GameReply(Guid.Parse(Game), 7, "Start", Guid.Parse(Ship),
            new("Refuel", Guid.Parse(Target), 2));
        var parsed = _codec.Decode(Bytes(text));
        Assert.Equal(expected, parsed);
        Assert.Equal(_codec.Encode(expected), _codec.Encode(parsed));
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData(Skip + Skip)]
    [InlineData(Header + "\"action\":\"Skip\",\"playerId\":\"a\"}")]
    [InlineData(Header + "\"action\":\"Skip\",\"step\":1}")]
    [InlineData(Header + "\"action\":\"Skip\",\"\\u0073tep\":0}")]
    [InlineData(Header + "\"action\":\"Skip\",\"parameters\":null}")]
    [InlineData(Header + "\"action\":\"Skip\",\"parameters\":{}}")]
    [InlineData(Header + "\"action\":\"Skip\",\"objectId\":\"" + Ship + "\"}")]
    [InlineData(Header + "\"action\":\"Fire\"}")]
    [InlineData(Header + "\"action\":\"Fire\",\"objectId\":\"" + Ship + "\"}")]
    [InlineData(Header + "\"action\":\"Fire\",\"parameters\":{}}")]
    [InlineData(Header + "\"action\":\"\\ud800\"}")]
    [InlineData(Header + "\"\\ud800\":\"Skip\"}")]
    public void RejectsMalformedOrAmbiguousInput(string text) =>
        Assert.Throws<FormatException>(() => _codec.Decode(Bytes(text)));

    [Theory]
    [InlineData("gameId")]
    [InlineData("Skip")]
    public void InvalidUtf8IsAFormatError(string token)
    {
        var bytes = Encoding.UTF8.GetBytes(Skip);
        bytes[Skip.IndexOf(token, StringComparison.Ordinal)] = 0xff;
        Assert.Throws<FormatException>(() => _codec.Decode(new(bytes)));
    }

    [Theory]
    [InlineData("\"version\":1,", "")]
    [InlineData("\"version\":1", "\"version\":2")]
    [InlineData(Game, "g1")]
    [InlineData(Game, "00000000-0000-0000-0000-000000000000")]
    [InlineData(Ship, "bad")]
    [InlineData(Ship, "00000000-0000-0000-0000-000000000000")]
    [InlineData("\"step\":0,", "")]
    [InlineData(":0,", ":-1,")]
    [InlineData(":0,", ":0.5,")]
    [InlineData(":0,", ":9223372036854775808,")]
    [InlineData(":0,", ":\"0\",")]
    [InlineData("\"action\":\"Fire\",", "")]
    [InlineData("Fire", "Unknown")]
    [InlineData("Fire", "fire")]
    [InlineData("{}", "[]")]
    [InlineData("{}", "{\"extra\":1}")]
    [InlineData("{}", "{\"amount\":2}")]
    [InlineData("{}", "{\"amount\":null}")]
    public void InvalidHeaderOrParametersFailBeforeDispatch(string from, string to) =>
        Assert.Throws<FormatException>(() => _codec.Decode(Bytes(Fire.Replace(from, to))));

    [Theory]
    [InlineData("Start", "{}")]
    [InlineData("Start", "{\"action\":\"Start\"}")]
    [InlineData("Start", "{\"action\":\"Refuel\"}")]
    [InlineData("Start", "{\"action\":\"Move\",\"amount\":1}")]
    [InlineData("Stop", "{\"action\":\"Missing\"}")]
    [InlineData("Stop", "{\"action\":\"Move\",\"amount\":1}")]
    [InlineData("Refuel", "{\"amount\":1}")]
    [InlineData("Refuel", "{\"targetId\":\"" + Target + "\"}")]
    [InlineData("Refuel", "{\"action\":\"Fire\",\"targetId\":\"" + Target + "\",\"amount\":1}")]
    [InlineData("Refuel", "{\"targetId\":\"" + Target + "\",\"amount\":0}")]
    [InlineData("Refuel", "{\"targetId\":\"" + Target + "\",\"amount\":1,\"amount\":2}")]
    [InlineData("Refuel", "{\"targetId\":\"00000000-0000-0000-0000-000000000000\",\"amount\":1}")]
    public void ParametersMustFitTheAddressedAction(string action, string parameters)
    {
        var frame = Fire.Replace("Fire", action).Replace("{}", parameters);
        Assert.Throws<FormatException>(() => _codec.Decode(Bytes(frame)));
    }

    private sealed class Fragment(ReadOnlyMemory<byte> bytes) : ReadOnlySequenceSegment<byte>
    {
        public ReadOnlySequence<byte> Join(ReadOnlyMemory<byte> tail)
        {
            Memory = bytes;
            var last = new Fragment(tail) { Memory = tail, RunningIndex = Memory.Length };
            Next = last;
            return new(this, 0, last, tail.Length);
        }
    }

    [Fact]
    public void LimitCountsAllSegmentsAndAnIncompleteMessageDoesNotPoisonTheNextOne()
    {
        var bytes = Encoding.UTF8.GetBytes(Fire);
        var first = new Fragment(bytes.AsMemory(0, 17));
        var exact = new JsonGameCodec(_schema, bytes.Length);
        Assert.Throws<FormatException>(() => exact.Decode(new(bytes.AsMemory(0, 17))));
        var valid = exact.Decode(first.Join(bytes.AsMemory(17)));
        Assert.Equal(bytes, exact.Encode(valid));
        Assert.Throws<FormatException>(() => exact.Decode(first.Join(Encoding.UTF8.GetBytes(Fire[17..] + " "))));
        Assert.Throws<FormatException>(() => new JsonGameCodec(_schema, bytes.Length - 1).Encode(valid));
        Assert.Throws<ArgumentOutOfRangeException>(() => new JsonGameCodec(_schema, 0));
        Assert.Equal(valid, _codec.Decode(Bytes(Fire.PadRight(16384))));
        Assert.Throws<FormatException>(() => _codec.Decode(Bytes(Fire.PadRight(16385))));
    }

    [Fact]
    public void ControlActionsCannotBecomeNestedActions()
    {
        foreach (var reserved in new[] { "Start", "Stop", "Skip" })
            Assert.Throws<ArgumentException>(() => _schema.Register(reserved, _ => true));
    }

    [Fact]
    public void SchemaAlsoValidatesInMemoryRepliesAndCanBeExtendedInOneScope()
    {
        var custom = new GameReply(Guid.Parse(Game), 0, "Scan", Guid.Parse(Ship), new());
        Assert.Throws<FormatException>(() => _schema.Validate(custom));
        Assert.Throws<FormatException>(() => _codec.Encode(custom));
        var caller = Ioc.Resolve<object>("IoC.Scope.Current");
        Assert.Throws<FormatException>(() =>
        {
            using var entered = GameScopes.Enter(GameScopes.Create());
            var other = new GameReplySchema();
            other.Register("Scan", p => p == new OrderParameters());
            var alternate = new JsonGameCodec(other);
            GameCodecs.Register(() => alternate);
            var codec = Ioc.Resolve<IGameCodec>("Endpoint.Codec");
            Assert.Same(alternate, codec);
            var secondGame = custom with { GameId = Guid.NewGuid() };
            Assert.Equal(secondGame, codec.Decode(new(codec.Encode(secondGame))));
            codec.Encode(secondGame with { Parameters = new(Amount: 2) });
        });
        Assert.Same(caller, Ioc.Resolve<object>("IoC.Scope.Current"));
        Assert.Throws<FormatException>(() => Ioc.Resolve<IGameCodec>("Endpoint.Codec").Encode(custom));
    }
}
