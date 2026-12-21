namespace SpaceBattle.Lib;

public sealed class PlayerProgramVersion
{
    public Guid Id { get; } = Guid.NewGuid();
    public int Number { get; }
    public string PlayerId { get; }
    public string Language { get; }
    public string Source { get; }

    internal PlayerProgramVersion(int number, string playerId, string language, string source)
    {
        Number = number;
        PlayerId = playerId;
        Language = language;
        Source = source;
    }
}
