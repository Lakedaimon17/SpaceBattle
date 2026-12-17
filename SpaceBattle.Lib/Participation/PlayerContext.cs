namespace SpaceBattle.Lib;

public sealed class PlayerContext
{
    public string PlayerId { get; }
    internal object Issuer { get; }

    internal PlayerContext(string playerId, object issuer)
    {
        PlayerId = playerId;
        Issuer = issuer;
    }
}
