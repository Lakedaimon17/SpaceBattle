namespace SpaceBattle.Lib;

public sealed class MatchCandidate
{
    public IReadOnlyList<Guid> ApplicationIds { get; }
    public BattleConfiguration Configuration { get; }

    public MatchCandidate(IEnumerable<Guid> applicationIds, BattleConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ApplicationIds = Array.AsReadOnly(applicationIds.ToArray());
        Configuration = configuration;
    }
}
