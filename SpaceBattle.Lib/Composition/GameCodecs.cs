namespace SpaceBattle.Lib;

public static class GameCodecs
{
    public static void RegisterJson(GameReplySchema schema, int maxBytes = JsonGameCodec.DefaultMaxBytes)
    {
        var codec = new JsonGameCodec(schema, maxBytes);
        Register(() => codec);
    }

    public static void Register(Func<IGameCodec> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        LocalGameComposition.Register("Endpoint.Codec", _ => create());
    }
}
